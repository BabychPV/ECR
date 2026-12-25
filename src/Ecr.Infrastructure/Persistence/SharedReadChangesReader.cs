// src/Ecr.Infrastructure/Persistence/SharedReadChangesReader.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="ISharedReadChanges"/>
/// <remarks>
/// One command. The keys of the records come from the indexes of the journals (document, month, moment) and are counted before a record is
/// looked up, so a long journal costs index entries and not records. The journal keeps the column ids of the template version of its moment:
/// after a move to another version they are found again by the codes of sheet, table and column; one that has no namesake (renamed or
/// removed) makes the answer unknown.
/// </remarks>
public sealed class SharedReadChangesReader(EcrDbContext db) : ISharedReadChanges
{
    /// <summary>The most records of values and rows together that are compared; with more the answer is unknown.</summary>
    internal const int MaxRecords = 2_000;

    /// <summary>The most lines of an answer: a deleted row is one record, but one line for each asked column.</summary>
    internal const int MaxAnswer = 20_000;

    private const byte UnknownLine = 0;
    private const byte CellLine = 1;
    private const byte FormulaLine = 2;

    private static readonly string Sql = $"""
        SET NOCOUNT ON;
        DECLARE @unknown bit = 0;
        DECLARE @c TABLE (Id int NOT NULL PRIMARY KEY);
        DECLARE @k TABLE (IsRow bit NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL, PRIMARY KEY (IsRow, ChangedAt, Id));
        DECLARE @w TABLE (TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL,
                          RowKey nvarchar(100) NOT NULL, Was nvarchar(1000) NULL, IsNow nvarchar(1000) NULL,
                          PRIMARY KEY (TableRowId, ColumnDefId, ChangedAt, Id));
        DECLARE @r TABLE (TableRowId bigint NOT NULL PRIMARY KEY, RowKey nvarchar(100) NOT NULL, TableDefId int NOT NULL,
                          TableInstanceId bigint NOT NULL, IsNew bit NOT NULL, IsGone bit NOT NULL);
        DECLARE @m TABLE (IsTable bit NOT NULL, Was int NOT NULL, IsNow int NULL, PRIMARY KEY (IsTable, Was));
        INSERT INTO @c (Id) SELECT DISTINCT CAST(j.[value] AS int) FROM OPENJSON(@columns) AS j;

        IF EXISTS (SELECT 1 FROM @c)
        BEGIN
            -- Whole months of the journal go to the archive. Without the right to read it: nothing younger than the least depth goes there.
            IF HAS_PERMS_BY_NAME(N'arc.AuditCellChange', N'OBJECT', N'SELECT') = 1
            BEGIN
                IF EXISTS (SELECT 1 FROM arc.AuditCellChange AS a WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                            WHERE a.DocumentId = @document AND a.PeriodKey = @period AND a.ChangedAt > @from)
                    SET @unknown = 1;
            END
            ELSE IF @from < DATEADD(MONTH, -@archived, SYSUTCDATETIME())
                SET @unknown = 1;

            IF @unknown = 0
            BEGIN
                INSERT INTO @k (IsRow, ChangedAt, Id)
                SELECT TOP (@rows + 1) x.IsRow, x.ChangedAt, x.Id
                  FROM (SELECT CAST(0 AS bit) AS IsRow, c.ChangedAt, c.Id
                          FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                         WHERE c.DocumentId = @document AND c.PeriodKey = @period AND c.ChangedAt > @from
                           AND c.Origin NOT IN (N'{CellChangeOrigins.CalcError}', N'{CellChangeOrigins.CalcErrorResolved}')
                        UNION ALL
                        SELECT CAST(1 AS bit), r.ChangedAt, r.Id
                          FROM aud.RowChange AS r WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                         WHERE r.DocumentId = @document AND r.PeriodKey = @period AND r.ChangedAt > @from) AS x;
                IF @@ROWCOUNT > @rows SET @unknown = 1;
            END
        END

        IF @unknown = 0 AND EXISTS (SELECT 1 FROM @k)
        BEGIN
            INSERT INTO @w (TableRowId, ColumnDefId, ChangedAt, Id, RowKey, Was, IsNow)
            SELECT c.TableRowId, c.ColumnDefId, c.ChangedAt, c.Id, c.RowKey, c.OldValue, c.NewValue
              FROM @k AS k
              JOIN aud.CellChange AS c ON c.ChangedAt = k.ChangedAt AND c.Id = k.Id
             WHERE k.IsRow = 0
            OPTION (LOOP JOIN);

            -- A record without a row is a mark "out of date", not a row.
            INSERT INTO @r (TableRowId, RowKey, TableDefId, TableInstanceId, IsNew, IsGone)
            SELECT x.TableRowId, x.RowKey, x.TableDefId, x.TableInstanceId,
                   CASE WHEN x.FirstAction = {(byte)RowChangeAction.Added} THEN 1 ELSE 0 END,
                   CASE WHEN x.Action = {(byte)RowChangeAction.Deleted} THEN 1 ELSE 0 END
              FROM (SELECT r.TableRowId, r.RowKey, r.TableDefId, r.TableInstanceId, r.Action,
                           FIRST_VALUE(r.Action) OVER (PARTITION BY r.TableRowId ORDER BY r.ChangedAt, r.Id ROWS UNBOUNDED PRECEDING) AS FirstAction,
                           ROW_NUMBER() OVER (PARTITION BY r.TableRowId ORDER BY r.ChangedAt DESC, r.Id DESC) AS N
                      FROM @k AS k
                      JOIN aud.RowChange AS r ON r.ChangedAt = k.ChangedAt AND r.Id = k.Id
                     WHERE k.IsRow = 1 AND r.TableRowId <> 0) AS x
             WHERE x.N = 1
            OPTION (LOOP JOIN);

            DECLARE @version int = (SELECT TOP (1) s.TemplateVersionId
                                      FROM @c AS c
                                      JOIN cfg.ColumnDef AS d ON d.Id = c.Id
                                      JOIN cfg.TableDef AS t ON t.Id = d.TableDefId
                                      JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId);
            INSERT INTO @m (IsTable, Was, IsNow)
            SELECT DISTINCT 0, w.ColumnDefId, w.ColumnDefId FROM @w AS w JOIN @c AS c ON c.Id = w.ColumnDefId;
            INSERT INTO @m (IsTable, Was, IsNow)
            SELECT 0, d.Id, n.Id
              FROM (SELECT DISTINCT w.ColumnDefId AS Id FROM @w AS w WHERE NOT EXISTS (SELECT 1 FROM @c AS c WHERE c.Id = w.ColumnDefId)) AS o
              JOIN cfg.ColumnDef AS d ON d.Id = o.Id
              JOIN cfg.TableDef AS t ON t.Id = d.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId AND s.TemplateVersionId <> @version
              LEFT JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = @version AND s2.Code = s.Code
              LEFT JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
              LEFT JOIN cfg.ColumnDef AS n ON n.TableDefId = t2.Id AND n.Code = d.Code AND n.IsDeleted = 0
            OPTION (LOOP JOIN);
            INSERT INTO @m (IsTable, Was, IsNow)
            SELECT 1, t.Id, t2.Id
              FROM (SELECT DISTINCT r.TableDefId AS Id FROM @r AS r) AS o
              JOIN cfg.TableDef AS t ON t.Id = o.Id
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              LEFT JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = @version AND s2.Code = s.Code
              LEFT JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
            OPTION (LOOP JOIN);
            IF EXISTS (SELECT 1 FROM @m WHERE IsNow IS NULL) SET @unknown = 1;
        END

        IF @unknown = 1
            SELECT CAST({UnknownLine} AS tinyint) AS Kind, CAST(NULL AS nvarchar(100)) AS RowKey, 0 AS Id;
        ELSE
            SELECT TOP (@answer + 1) a.Kind, a.RowKey, a.Id
              FROM (SELECT CAST({CellLine} AS tinyint) AS Kind, v.RowKey, v.ColumnDefId AS Id
                      FROM (SELECT w.TableRowId, w.RowKey, m.IsNow AS ColumnDefId, w.IsNow,
                                   FIRST_VALUE(w.Was) OVER (PARTITION BY w.TableRowId, m.IsNow ORDER BY w.ChangedAt, w.Id ROWS UNBOUNDED PRECEDING) AS Was,
                                   ROW_NUMBER() OVER (PARTITION BY w.TableRowId, m.IsNow ORDER BY w.ChangedAt DESC, w.Id DESC) AS N
                              FROM @w AS w
                              JOIN @m AS m ON m.IsTable = 0 AND m.Was = w.ColumnDefId
                              JOIN @c AS c ON c.Id = m.IsNow) AS v
                      JOIN cfg.ColumnDef AS d ON d.Id = v.ColumnDefId
                      LEFT JOIN doc.TableRow AS tr ON tr.PeriodKey = @period AND tr.Id = v.TableRowId
                      LEFT JOIN doc.TableInstance AS ti ON ti.PeriodKey = @period AND ti.Id = tr.TableInstanceId
                     WHERE v.N = 1 AND ti.SheetCopyId IS NULL
                       AND ISNULL(v.Was, N'') COLLATE Latin1_General_BIN2 <> ISNULL(v.IsNow, N'') COLLATE Latin1_General_BIN2
                       -- A text is compared letter by letter, elsewhere 0.5 is 0.50.
                       AND NOT (d.DataType <> {(byte)CellDataType.String} AND TRY_CONVERT(decimal(38,12), v.Was) IS NOT NULL
                                AND TRY_CONVERT(decimal(38,12), v.IsNow) IS NOT NULL
                                AND TRY_CONVERT(decimal(38,12), v.Was) = TRY_CONVERT(decimal(38,12), v.IsNow))
                       AND NOT EXISTS (SELECT 1 FROM @r AS r WHERE r.TableRowId = v.TableRowId AND r.IsNew = 1 AND r.IsGone = 1)
                    UNION ALL
                    SELECT CAST({CellLine} AS tinyint), r.RowKey, c.Id
                      FROM @r AS r
                      JOIN @m AS m ON m.IsTable = 1 AND m.Was = r.TableDefId
                      JOIN cfg.ColumnDef AS d ON d.TableDefId = m.IsNow
                      JOIN @c AS c ON c.Id = d.Id
                      LEFT JOIN doc.TableInstance AS ti ON ti.PeriodKey = @period AND ti.Id = r.TableInstanceId
                     WHERE ti.SheetCopyId IS NULL AND NOT (r.IsNew = 1 AND r.IsGone = 1)
                    UNION ALL
                    SELECT CAST({FormulaLine} AS tinyint), NULL, f.Id
                      FROM (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON(@formulas) AS j) AS f
                     WHERE EXISTS (SELECT 1
                                     FROM cfg.RegistryUse AS u
                                     JOIN cfg.RegistryDef AS rd ON rd.Id = u.RegistryDefId AND rd.DataChangedAt > @since
                                    WHERE u.SourceKind = {Domain.Entities.Configuration.RegistryUse.TemplateFormulaSource} AND u.SourceId = f.Id)) AS a
            OPTION (LOOP JOIN);
        """;

    /// <inheritdoc />
    public async Task<SharedReadChanges> FindAsync(
        long documentId, int firstPeriodKey, DateTime since, IReadOnlyCollection<int> columnDefIds, IReadOnlyCollection<int> formulaDefIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        ArgumentNullException.ThrowIfNull(formulaDefIds);
        if (columnDefIds.Count == 0 && formulaDefIds.Count == 0)
        {
            return new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int>());
        }

        // The journal has whole milliseconds: "after the moment" is "after its millisecond", and a value of the type of the column lets the
        // server skip the months of the journal before it.
        var from = since.AddTicks(-(since.Ticks % TimeSpan.TicksPerMillisecond));
        var lines = await db.Database
            .SqlQueryRaw<Line>(
                Sql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@period", firstPeriodKey),
                new SqlParameter("@from", SqlDbType.DateTime2) { Scale = 3, Value = from },
                new SqlParameter("@since", SqlDbType.DateTime2) { Value = since },
                new SqlParameter("@archived", RetentionSettings.MinAuditMonths),
                new SqlParameter("@rows", MaxRecords),
                new SqlParameter("@answer", MaxAnswer),
                new SqlParameter("@columns", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(columnDefIds) },
                new SqlParameter("@formulas", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(formulaDefIds) })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return lines.Count > MaxAnswer || lines.Exists(l => l.Kind == UnknownLine)
            ? new SharedReadChanges(true, new HashSet<(string, int)>(), new HashSet<int>())
            : new SharedReadChanges(
                false,
                lines.Where(l => l.Kind == CellLine).Select(l => (l.RowKey!, l.Id)).ToHashSet(),
                lines.Where(l => l.Kind == FormulaLine).Select(l => l.Id).ToHashSet());
    }

    private sealed record Line(byte Kind, string? RowKey, int Id);
}
