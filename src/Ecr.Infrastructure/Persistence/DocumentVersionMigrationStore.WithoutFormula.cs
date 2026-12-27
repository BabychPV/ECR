// src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Point 61: the numbers of formulas that the new version does not have (<see cref="ColumnsWithoutFormula"/>).</summary>
public sealed partial class DocumentVersionMigrationStore
{
    /// <summary>
    /// The columns, N is their place in the list; and the rows of each. Id is the column of the cells, CellTableDefId and SheetDefId are of its version: the
    /// numbers, their parts by permit and the approvals have been moved when they are taken, and before the move (@moved = 0) the approvals are those of the
    /// source. The tables of the months change version later, so theirs is always the table of the source column. @closed: closed for the document, also by the
    /// rule of its template alone.
    /// </summary>
    private const string WithoutFormulaColumnsSql = """
        DECLARE @column TABLE (N int NOT NULL PRIMARY KEY, SourceId int NOT NULL, Id int NOT NULL, TableDefId int NOT NULL,
                               CellTableDefId int NOT NULL, SheetDefId int NOT NULL, Mon int NOT NULL, OnceForYear bit NOT NULL, AllRows bit NOT NULL);
        INSERT INTO @column (N, SourceId, Id, TableDefId, CellTableDefId, SheetDefId, Mon, OnceForYear, AllRows)
        SELECT j.n, j.s, j.c, s.TableDefId, c.TableDefId, t.SheetDefId, j.m, j.o, j.a
          FROM OPENJSON(@columns) WITH (n int, s int, c int, m int, o bit, a bit) AS j
          JOIN cfg.ColumnDef AS s ON s.Id = j.s
          JOIN cfg.ColumnDef AS c ON c.Id = j.c
          JOIN cfg.TableDef AS t ON t.Id = CASE WHEN @moved = 1 THEN c.TableDefId ELSE s.TableDefId END;
        DECLARE @row TABLE (N int NOT NULL, RowKey nvarchar(100) NOT NULL, PRIMARY KEY (N, RowKey));
        INSERT INTO @row (N, RowKey) SELECT r.n, r.k FROM OPENJSON(@rows) WITH (n int, k nvarchar(100)) AS r;
        DECLARE @closed TABLE (DocumentId bigint NOT NULL, PeriodKey int NOT NULL, PRIMARY KEY (DocumentId, PeriodKey));
        INSERT INTO @closed (DocumentId, PeriodKey) SELECT x.d, x.p FROM OPENJSON(@closedMonths) WITH (d bigint, p int) AS x;
        """;

    /// <summary>
    /// The numbers: calculated, not typed by a person. A submitted, approved or closed month keeps its own; a number that a year sheet keeps once is shown in
    /// all months, so one such month of the year keeps it. The same text before the move, for the preview, and after it.
    /// </summary>
    private const string WithoutFormulaNumbersSql = """
          FROM doc.Document AS d
          JOIN doc.TableInstance AS i ON i.DocumentId = d.Id AND i.PeriodKey >= @fromPeriodKey
          JOIN @column AS k ON k.TableDefId = i.TableDefId AND (k.Mon = 0 OR k.Mon = i.PeriodKey % 100)
          JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
          JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = k.Id
         WHERE d.ProjectId = @projectId AND v.IsCalculated = 1
           AND (@templateId IS NULL OR d.TemplateId = @templateId OR (d.TemplateId IS NULL AND @isPrimary = 1))
           AND k.AllRows = CASE WHEN EXISTS (SELECT 1 FROM @row AS f WHERE f.N = k.N AND f.RowKey = r.RowKey) THEN 0 ELSE 1 END
           AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o
                            WHERE o.PeriodKey = v.PeriodKey AND o.TableRowId = v.TableRowId AND o.ColumnDefId = v.ColumnDefId)
           AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = i.DocumentId AND a.SheetDefId = k.SheetDefId AND a.Status IN (1, 2)
                              AND (a.SheetCopyId = i.SheetCopyId OR (a.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                              AND (a.PeriodKey = i.PeriodKey OR (k.OnceForYear = 1 AND a.PeriodKey / 100 = i.PeriodKey / 100)))
           AND NOT EXISTS (SELECT 1 FROM @closed AS p
                            WHERE p.DocumentId = d.Id AND (p.PeriodKey = i.PeriodKey OR (k.OnceForYear = 1 AND p.PeriodKey / 100 = i.PeriodKey / 100)))
        """;

    /// <summary>One portion of the numbers, with the parts by permit that divided them.</summary>
    internal const string TakeNumbersWithoutFormulaSql = WithoutFormulaColumnsSql + """

        DECLARE @gone TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, DocumentId bigint NOT NULL,
                             TableDefId int NOT NULL, SheetCopyId bigint NULL, RowKey nvarchar(100) NOT NULL, ValueNumeric decimal(34, 16) NULL,
                             ValueString nvarchar(max) NULL, PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT INTO @gone (PeriodKey, TableRowId, ColumnDefId, DocumentId, TableDefId, SheetCopyId, RowKey, ValueNumeric, ValueString)
        SELECT TOP (@batch) v.PeriodKey, v.TableRowId, v.ColumnDefId, i.DocumentId, k.CellTableDefId, i.SheetCopyId, r.RowKey, v.ValueNumeric, v.ValueString

        """ + WithoutFormulaNumbersSql + """

        OPTION (RECOMPILE);
        DELETE v
          FROM @gone AS g
          JOIN doc.CellValue AS v ON v.PeriodKey = g.PeriodKey AND v.TableRowId = g.TableRowId AND v.ColumnDefId = g.ColumnDefId
        OPTION (RECOMPILE);
        DELETE p
          FROM @gone AS g
          JOIN doc.CellPermitPart AS p
            ON p.PeriodKey = g.PeriodKey AND p.DocumentId = g.DocumentId AND p.TableDefId = g.TableDefId AND p.RowKey = g.RowKey
               AND p.ColumnDefId = g.ColumnDefId AND (p.SheetCopyId = g.SheetCopyId OR (p.SheetCopyId IS NULL AND g.SheetCopyId IS NULL))
        OPTION (RECOMPILE);
        SELECT PeriodKey, TableRowId, ColumnDefId, DocumentId, RowKey, ValueNumeric, ValueString FROM @gone;
        """;

    /// <summary>How many a person sees now, by column of the source version and month. A cell stands in one of the columns the list names for it.</summary>
    internal const string CountNumbersWithoutFormulaSql = WithoutFormulaColumnsSql + """

        SELECT k.SourceId AS SourceColumnDefId, i.PeriodKey, COUNT_BIG(*) AS Numbers

        """ + WithoutFormulaNumbersSql + """

           AND r.IsDeleted = 0 AND v.IsEmpty = 0
         GROUP BY k.SourceId, i.PeriodKey
        OPTION (RECOMPILE);
        """;

    /// <inheritdoc />
    public async Task<ColumnFillers> ReadFillersAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        if (columnDefIds.Count == 0)
        {
            return ColumnFillers.None;
        }

        // As one parameter: a version may have thousands of columns.
        var ids = JsonSerializer.Serialize(columnDefIds.Distinct());
        var bound = await db.Database.SqlQuery<int>(
                $"""
                SELECT DISTINCT b.ColumnDefId AS Value
                  FROM OPENJSON({ids}) AS j JOIN cfg.CalculationBinding AS b ON b.ColumnDefId = CAST(j.[value] AS int) AND b.IsActive = 1
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var rollups = await db.Database.SqlQuery<RollupInto>(
                $"""
                SELECT c.Id AS ColumnDefId, c.Code, r.MapJson
                  FROM OPENJSON({ids}) AS j
                  JOIN cfg.ColumnDef AS c ON c.Id = CAST(j.[value] AS int)
                  JOIN cfg.TableRelationDef AS r ON r.TargetTableDefId = c.TableDefId AND r.IsActive = 1 AND r.RelationKind = {(byte)TableRelationKind.Rollup}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var targets = rollups.Select(r => r.MapJson ?? string.Empty).Distinct(StringComparer.Ordinal).ToDictionary(
            m => m, m => RelationSpecParser.ParseRollup(m) is { IsOk: true, Value: { } spec } ? spec.TargetColumn : null, StringComparer.Ordinal);
        return new ColumnFillers(
            rollups.Where(r => string.Equals(targets[r.MapJson ?? string.Empty], r.Code, StringComparison.Ordinal)).Select(r => r.ColumnDefId).ToHashSet(),
            bound.ToHashSet());
    }

    private sealed record RollupInto(int ColumnDefId, string Code, string? MapJson);

    /// <inheritdoc />
    public async Task<IReadOnlyList<NumberWithoutFormula>> TakeNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, IReadOnlyCollection<CalculationTarget> closed, int batch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);
        using var timeout = ExtendTimeout();
        return await db.Database
            .SqlQueryRaw<NumberWithoutFormula>(
                TakeNumbersWithoutFormulaSql,
                [
                    .. WithoutFormulaParameters(projectId, fromPeriodKey, [.. columns.Select(c => (c, c.TargetColumnDefId))], closed, moved: true),
                    new SqlParameter("@batch", batch),
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NumbersWithoutFormulaCount>> CountNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, IReadOnlyCollection<CalculationTarget> closed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);

        // After a move that was stopped a part of the numbers stands in the new columns already.
        List<(ColumnWithoutFormula Column, int Id)> places =
        [
            .. columns.Select(c => (c, c.TargetColumnDefId)),
            .. columns.Where(c => c.SourceColumnDefId != c.TargetColumnDefId).Select(c => (c, c.SourceColumnDefId)),
        ];
        using var timeout = ExtendTimeout();
        return await db.Database
            .SqlQueryRaw<NumbersWithoutFormulaCount>(
                CountNumbersWithoutFormulaSql,
                WithoutFormulaParameters(projectId, fromPeriodKey, places, closed, moved: false))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>After the move a column of a month holds that month alone, so the month is asked only before it.</summary>
    private object[] WithoutFormulaParameters(
        int projectId, int fromPeriodKey, IReadOnlyList<(ColumnWithoutFormula Column, int Id)> columns, IReadOnlyCollection<CalculationTarget> closed, bool moved)
        =>
        [
            new SqlParameter("@projectId", projectId),
            new SqlParameter("@fromPeriodKey", fromPeriodKey),
            new SqlParameter("@columns", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(
                    columns.Select((c, n) => new
                    {
                        n, s = c.Column.SourceColumnDefId, c = c.Id, m = moved ? 0 : c.Column.Month, o = c.Column.OnceForYear, a = c.Column.AllRows,
                    })),
            },
            new SqlParameter("@rows", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(columns.SelectMany((c, n) => c.Column.Rows.Select(k => new { n, k }))),
            },
            new SqlParameter("@closedMonths", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(closed.Select(t => new { d = t.DocumentId, p = t.PeriodKey.Value })),
            },
            new SqlParameter("@moved", moved),
            TemplateParameter(),
            PrimaryParameter(),
        ];
}
