// src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Templates;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Point 61: the numbers of formulas that the new version does not have (<see cref="ColumnsWithoutFormula"/>).</summary>
public sealed partial class DocumentVersionMigrationStore
{
    /// <summary>
    /// One portion of the numbers, with the parts by permit that divided them. A submitted or approved month keeps its own; a number that a year sheet keeps
    /// once is shown in all months, so one such month of the year keeps it.
    /// </summary>
    internal const string TakeNumbersWithoutFormulaSql = """
        DECLARE @column TABLE (Id int NOT NULL PRIMARY KEY, TableDefId int NOT NULL);
        INSERT INTO @column (Id, TableDefId) SELECT c.c, c.t FROM OPENJSON(@columns) WITH (c int, t int) AS c;
        DECLARE @filled TABLE (ColumnDefId int NOT NULL, RowDefId int NOT NULL, PRIMARY KEY (ColumnDefId, RowDefId));
        INSERT INTO @filled (ColumnDefId, RowDefId) SELECT f.c, f.r FROM OPENJSON(@filledRows) WITH (c int, r int) AS f;
        DECLARE @gone TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, DocumentId bigint NOT NULL,
                             TableDefId int NOT NULL, SheetCopyId bigint NULL, RowKey nvarchar(100) NOT NULL, ValueNumeric decimal(34, 16) NULL,
                             ValueString nvarchar(max) NULL, PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        DELETE TOP (@batch) v
        OUTPUT deleted.PeriodKey, deleted.TableRowId, deleted.ColumnDefId, i.DocumentId, i.TableDefId, i.SheetCopyId, r.RowKey, deleted.ValueNumeric,
               deleted.ValueString
          INTO @gone (PeriodKey, TableRowId, ColumnDefId, DocumentId, TableDefId, SheetCopyId, RowKey, ValueNumeric, ValueString)
          FROM doc.Document AS d
          JOIN doc.TableInstance AS i ON i.DocumentId = d.Id AND i.PeriodKey >= @fromPeriodKey
          JOIN @column AS k ON k.TableDefId = i.TableDefId
          JOIN cfg.ColumnDef AS c ON c.Id = k.Id
          JOIN cfg.TableDef AS t ON t.Id = k.TableDefId
          JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
          JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = k.Id
         WHERE d.ProjectId = @projectId AND v.IsCalculated = 1
           AND (@templateId IS NULL OR d.TemplateId = @templateId OR (d.TemplateId IS NULL AND @isPrimary = 1))
           AND NOT EXISTS (SELECT 1 FROM @filled AS f WHERE f.ColumnDefId = k.Id AND f.RowDefId = r.RowDefId)
           AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = i.DocumentId AND a.SheetDefId = t.SheetDefId AND a.Status IN (1, 2)
                              AND (a.SheetCopyId = i.SheetCopyId OR (a.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                              AND (a.PeriodKey = i.PeriodKey
                                   OR ((@yearTarget = 1 OR (@allVersions = 1 AND t.LayoutKind = 0)) -- TableLayoutKind.MonthsInColumns
                                       AND c.IsMonthColumn = 0 AND a.PeriodKey / 100 = i.PeriodKey / 100)))
        OPTION (RECOMPILE);
        DELETE p
          FROM @gone AS g
          JOIN doc.CellPermitPart AS p
            ON p.PeriodKey = g.PeriodKey AND p.DocumentId = g.DocumentId AND p.TableDefId = g.TableDefId AND p.RowKey = g.RowKey
               AND p.ColumnDefId = g.ColumnDefId AND (p.SheetCopyId = g.SheetCopyId OR (p.SheetCopyId IS NULL AND g.SheetCopyId IS NULL))
        OPTION (RECOMPILE);
        SELECT PeriodKey, TableRowId, ColumnDefId, DocumentId, RowKey, ValueNumeric, ValueString FROM @gone;
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnWithoutFormula>> WithoutRollupTargetsAsync(IReadOnlyList<ColumnWithoutFormula> columns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            return columns;
        }

        var tables = columns.Select(c => c.TableDefId).Distinct().ToList();
        var maps = await db.TableRelations.AsNoTracking()
            .Where(r => r.IsActive && r.RelationKind == TableRelationKind.Rollup && tables.Contains(r.TargetTableDefId))
            .Select(r => new { r.TargetTableDefId, r.MapJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (maps.Count == 0)
        {
            return columns;
        }

        var filled = maps
            .Select(m => (m.TargetTableDefId, Code: RelationSpecParser.ParseRollup(m.MapJson) is { IsOk: true, Value: { } spec } ? spec.TargetColumn : null))
            .ToHashSet();
        var ids = columns.Select(c => c.ColumnDefId).ToList();
        var codes = await db.ColumnDefs.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code, ct).ConfigureAwait(false);
        return [.. columns.Where(c => !filled.Contains((c.TableDefId, codes[c.ColumnDefId])))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NumberWithoutFormula>> TakeNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, bool yearTarget, int batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);
        using var timeout = ExtendTimeout();
        return await db.Database
            .SqlQueryRaw<NumberWithoutFormula>(
                TakeNumbersWithoutFormulaSql,
                new SqlParameter("@projectId", projectId),
                new SqlParameter("@fromPeriodKey", fromPeriodKey),
                new SqlParameter("@batch", batch),
                new SqlParameter("@columns", System.Data.SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(columns.Select(c => new { c = c.ColumnDefId, t = c.TableDefId })),
                },
                new SqlParameter("@filledRows", System.Data.SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(columns.SelectMany(c => c.FilledRows.Select(r => new { c = c.ColumnDefId, r }))),
                },
                new SqlParameter("@yearTarget", yearTarget),
                new SqlParameter("@allVersions", monthRouter?.AllVersions ?? false),
                TemplateParameter(),
                PrimaryParameter())
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
