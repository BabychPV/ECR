// src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.TypedNumbers.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>F183: what the preview of a move needs to name the typed numbers it would make unknown (<see cref="TypedNumberDoubts"/>).</summary>
public sealed partial class DocumentVersionMigrationStore
{
    /// <summary>
    /// The renames of the project in one template, then every column under a path they or the asked ones mention. A project that has renamed nothing gets
    /// no row and reads no definition.
    /// </summary>
    /// <remarks>The versions of the tables concerned are looked up first, and the columns of each are read at one go from <c>UQ_ColumnDef</c>.</remarks>
    internal const string ColumnHistorySql = """
        DECLARE @template int = (SELECT v.TemplateId FROM cfg.TemplateVersion AS v WHERE v.Id = @versionId);
        DECLARE @pair TABLE (FromId int NOT NULL, ToId int NOT NULL, IsGlobal bit NOT NULL, PRIMARY KEY (FromId, ToId));
        INSERT INTO @pair (FromId, ToId, IsGlobal)
        SELECT p.FromId, p.ToId, MIN(p.IsGlobal)
          FROM (SELECT rp.FromColumnDefId AS FromId, rp.ToColumnDefId AS ToId, 0 AS IsGlobal FROM cfg.ColumnRenameProject AS rp WHERE rp.ProjectId = @projectId
                UNION ALL
                SELECT r.FromColumnDefId, r.ToColumnDefId, 1 FROM cfg.ColumnRename AS r WHERE r.IsLegacyGlobal = 1) AS p
          JOIN cfg.ColumnDef AS c ON c.Id = p.FromId
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.TemplateId = @template
         GROUP BY p.FromId, p.ToId;
        DECLARE @path TABLE (SheetCode nvarchar(128) NOT NULL, TableCode nvarchar(128) NOT NULL, ColumnCode nvarchar(128) NOT NULL,
                             PRIMARY KEY (SheetCode, TableCode, ColumnCode));
        INSERT INTO @path (SheetCode, TableCode, ColumnCode)
        SELECT DISTINCT s.Code, t.Code, c.Code
          FROM (SELECT FromId AS Id FROM @pair UNION SELECT ToId FROM @pair UNION SELECT CAST([value] AS int) FROM OPENJSON(@ids)) AS e
          JOIN cfg.ColumnDef AS c ON c.Id = e.Id
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId;
        SELECT c.Id AS Id, v.Id AS VersionId, CONCAT(s.Code, N'.', t.Code, N'.', c.Code) AS Path, c.Code AS Code, 0 AS RenamedToId, CAST(0 AS bit) AS IsGlobal
          FROM (SELECT DISTINCT SheetCode, TableCode FROM @path) AS k
          JOIN cfg.TemplateVersion AS v ON v.TemplateId = @template
          JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id AND s.Code = k.SheetCode
          JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = k.TableCode
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id
         WHERE EXISTS (SELECT 1 FROM @path AS p WHERE p.SheetCode = k.SheetCode AND p.TableCode = k.TableCode AND p.ColumnCode = c.Code)
        UNION ALL
        SELECT FromId, 0, N'', N'', ToId, IsGlobal FROM @pair;
        """;

    /// <summary>
    /// The cells with a typed number that no certain entry has replaced by a later number, and that the load may not know as typed: the entry is in doubt, or
    /// a later one says that the cell was emptied. This cell holds a number, so another one was emptied; the load cannot see that. A number the project has
    /// left behind on another version can no longer be lost: the cell has to hold something. Also a typed number in a cell that the new version connects
    /// to a source (<c>@bindings</c>): there only the mark of a manual value holds a number. The move sets it itself (F190), but leaves a submitted or
    /// approved month as it is: only those are counted. In a table kept once a year - by the layout of the target (<c>@yearTarget</c>) or on a server that
    /// keeps every table with months in columns so (<c>@allVersions</c>) - any month of the year counts for a column all months share.
    /// </summary>
    /// <remarks>
    /// The last entry of a column is the one with the highest <c>Id</c>, as in <c>IntegrationCellPatcher.ManualCellsSql</c>. The index of the journal is
    /// read once for each document; the last entries are looked up in the table only for a cell with one in doubt or with several. ⛔ The time of
    /// an entry has the type of the journal, which is divided by it: with another precision every look-up opens all months. Who wrote an entry
    /// is read from the second index first, once for each document: a cell only the source has written needs no look-up. The number is
    /// looked for in both versions, by month in the column of each: a move that was interrupted has put a part of the rows into the other one.
    /// </remarks>
    internal const string TypedNumbersInDoubtSql = $"""
        DECLARE @asked TABLE (EntryId int NOT NULL, SourceId int NOT NULL, TargetId int NULL, InDoubt bit NOT NULL);
        INSERT INTO @asked (EntryId, SourceId, TargetId, InDoubt)
        SELECT e.j, e.s, e.t, e.d FROM OPENJSON(@entries) WITH (j int, s int, t int, d bit) AS e;
        DECLARE @entry TABLE (EntryId int NOT NULL, SourceId int NOT NULL, InDoubt bit NOT NULL, PRIMARY KEY (EntryId, SourceId));
        INSERT INTO @entry (EntryId, SourceId, InDoubt) SELECT EntryId, SourceId, MAX(CAST(InDoubt AS int)) FROM @asked GROUP BY EntryId, SourceId;
        DECLARE @place TABLE (SourceId int NOT NULL, ColumnDefId int NOT NULL, PRIMARY KEY (SourceId, ColumnDefId));
        INSERT INTO @place (SourceId, ColumnDefId) SELECT SourceId, SourceId FROM @asked UNION SELECT SourceId, TargetId FROM @asked WHERE TargetId IS NOT NULL;
        DECLARE @bound TABLE (SourceId int NOT NULL, RowKey nvarchar(100) NOT NULL, MonthNumber int NULL, INDEX IX_bound CLUSTERED (SourceId, RowKey));
        INSERT INTO @bound (SourceId, RowKey, MonthNumber) SELECT b.s, b.r, b.m FROM OPENJSON(@bindings) WITH (s int, r nvarchar(100), m int) AS b;
        DECLARE @column TABLE (Id int NOT NULL PRIMARY KEY);
        INSERT INTO @column (Id) SELECT DISTINCT EntryId FROM @entry;
        DECLARE @last TABLE (RowId bigint NOT NULL, ColumnDefId int NOT NULL, LastId bigint NOT NULL, ChangedAt datetime2(3) NOT NULL,
                             PRIMARY KEY (RowId, ColumnDefId));
        INSERT INTO @last (RowId, ColumnDefId, LastId, ChangedAt)
        SELECT k.TableRowId, k.ColumnDefId, k.Id, k.ChangedAt
          FROM (SELECT c.TableRowId, c.ColumnDefId, c.Id, c.ChangedAt,
                       ROW_NUMBER() OVER (PARTITION BY c.DocumentId, c.TableRowId, c.ColumnDefId ORDER BY c.Id DESC) AS Place
                  FROM doc.Document AS d
                 INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId))) ON c.DocumentId = d.Id
                 INNER HASH JOIN @column AS e ON e.Id = c.ColumnDefId
                 WHERE d.ProjectId = @projectId
                   AND (@templateId IS NULL OR d.TemplateId = @templateId OR (d.TemplateId IS NULL AND @isPrimary = 1))) AS k
         WHERE k.Place = 1
        OPTION (RECOMPILE);
        DECLARE @cell TABLE (RowId bigint NOT NULL, SourceId int NOT NULL, LastId bigint NOT NULL, ChangedAt datetime2(3) NOT NULL,
                             InDoubt bit NOT NULL, PRIMARY KEY (RowId, SourceId, LastId));
        INSERT INTO @cell (RowId, SourceId, LastId, ChangedAt, InDoubt)
        SELECT k.RowId, k.SourceId, k.LastId, k.ChangedAt, k.InDoubt
          FROM (SELECT l.RowId, e.SourceId, l.LastId, l.ChangedAt, e.InDoubt,
                       MAX(CASE WHEN e.InDoubt = 1 THEN 1 ELSE 0 END) OVER (PARTITION BY l.RowId, e.SourceId) AS AnyDoubt,
                       COUNT(*) OVER (PARTITION BY l.RowId, e.SourceId) AS Entries
                  FROM @last AS l
                 INNER HASH JOIN @entry AS e ON e.EntryId = l.ColumnDefId) AS k
         WHERE k.AnyDoubt = 1 OR k.Entries > 1 OR EXISTS (SELECT 1 FROM @bound AS b WHERE b.SourceId = k.SourceId)
        OPTION (RECOMPILE);
        DECLARE @person TABLE (RowId bigint NOT NULL, SourceId int NOT NULL, PRIMARY KEY (RowId, SourceId));
        IF EXISTS (SELECT 1 FROM @cell)
            INSERT INTO @person (RowId, SourceId)
            SELECT DISTINCT k.RowId, k.SourceId
              FROM doc.Document AS d
             INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId))) ON c.DocumentId = d.Id
             INNER HASH JOIN @cell AS k ON k.LastId = c.Id
             WHERE d.ProjectId = @projectId AND c.PeriodKey >= @fromPeriodKey AND c.Origin IN ({CellChangeOrigins.HumanOriginsSql})
               AND (@templateId IS NULL OR d.TemplateId = @templateId OR (d.TemplateId IS NULL AND @isPrimary = 1))
            OPTION (RECOMPILE);
        DECLARE @said TABLE (RowId bigint NOT NULL, SourceId int NOT NULL, LastId bigint NOT NULL, PeriodKey int NOT NULL,
                             InDoubt bit NOT NULL, IsNumber bit NOT NULL, IsTyped bit NOT NULL, PRIMARY KEY (RowId, SourceId, LastId));
        INSERT INTO @said (RowId, SourceId, LastId, PeriodKey, InDoubt, IsNumber, IsTyped)
        SELECT k.RowId, k.SourceId, k.LastId, c.PeriodKey, k.InDoubt, IIF(DATALENGTH(c.NewValue) > 0, 1, 0),
               IIF(DATALENGTH(c.NewValue) > 0 AND c.Origin IN ({CellChangeOrigins.HumanOriginsSql}), 1, 0)
          FROM @person AS p
         INNER HASH JOIN @cell AS k ON k.RowId = p.RowId AND k.SourceId = p.SourceId
         INNER LOOP JOIN aud.CellChange AS c ON c.ChangedAt = k.ChangedAt AND c.Id = k.LastId
         WHERE c.PeriodKey >= @fromPeriodKey
        OPTION (RECOMPILE);
        SELECT n.SourceId AS ColumnDefId, COUNT_BIG(*) AS Numbers
          FROM (SELECT DISTINCT o.RowId, o.SourceId
                  FROM (SELECT s.RowId, s.SourceId, s.PeriodKey, s.LastId, s.InDoubt, s.IsTyped,
                               MAX(CASE WHEN s.InDoubt = 0 AND s.IsNumber = 1 THEN s.LastId END) OVER (PARTITION BY s.RowId, s.SourceId) AS NumberId,
                               MAX(CASE WHEN s.IsNumber = 0 THEN s.LastId END) OVER (PARTITION BY s.RowId, s.SourceId) AS EmptiedId
                          FROM @said AS s) AS o
                 WHERE o.IsTyped = 1 AND o.LastId >= ISNULL(o.NumberId, 0)
                   AND EXISTS (SELECT 1 FROM doc.TableRow AS r
                                WHERE r.PeriodKey = o.PeriodKey AND r.Id = o.RowId AND r.IsDeleted = 0
                                  AND (o.InDoubt = 1 OR o.EmptiedId > o.LastId
                                       OR (EXISTS (SELECT 1 FROM @bound AS b
                                                     JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId AND i.SheetCopyId IS NULL
                                                     JOIN cfg.TableDef AS td ON td.Id = i.TableDefId
                                                     JOIN wf.ApprovalState AS a ON a.DocumentId = i.DocumentId AND a.SheetDefId = td.SheetDefId
                                                                               AND a.SheetCopyId IS NULL AND a.Status IN (1, 2)
                                                                               AND (a.PeriodKey = i.PeriodKey
                                                                                    OR ((@yearTarget = 1 OR (@allVersions = 1 AND td.LayoutKind = 0)) -- TableLayoutKind.MonthsInColumns
                                                                                        AND b.MonthNumber IS NULL AND a.PeriodKey / 100 = i.PeriodKey / 100
                                                                                        AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS own WHERE own.Id = b.SourceId AND own.IsMonthColumn = 1)))
                                                    WHERE b.SourceId = o.SourceId AND b.RowKey = r.RowKey
                                                      AND (b.MonthNumber IS NULL OR b.MonthNumber = o.PeriodKey % 100))
                                           AND NOT EXISTS (SELECT 1 FROM @place AS m
                                                             JOIN doc.CellFormulaOverride AS f ON f.ColumnDefId = m.ColumnDefId
                                                            WHERE m.SourceId = o.SourceId AND f.PeriodKey = o.PeriodKey AND f.TableRowId = o.RowId))))
                   AND EXISTS (SELECT 1 FROM @place AS p
                                 JOIN doc.CellValue AS v ON v.ColumnDefId = p.ColumnDefId
                                WHERE p.SourceId = o.SourceId AND v.PeriodKey = o.PeriodKey AND v.TableRowId = o.RowId AND v.IsEmpty = 0)) AS n
         GROUP BY n.SourceId
        OPTION (RECOMPILE);
        """;

    /// <summary>A row of <see cref="ColumnHistorySql"/>.</summary>
    private sealed record ColumnHistoryRow(int Id, int VersionId, string Path, string Code, int RenamedToId, bool IsGlobal);

    /// <summary>A row of <see cref="TypedNumbersInDoubtSql"/>.</summary>
    private sealed record TypedNumbersRow(int ColumnDefId, long Numbers);

    /// <inheritdoc />
    public async Task<ColumnHistory> ReadColumnHistoryAsync(int projectId, int versionId, IReadOnlyCollection<int> columnIds, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<ColumnHistoryRow>(
                ColumnHistorySql,
                new SqlParameter("@projectId", projectId),
                new SqlParameter("@versionId", versionId),
                new SqlParameter("@ids", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(columnIds) })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new ColumnHistory(
            [.. rows.Where(r => r.RenamedToId == 0).Select(r => new ColumnOfVersion(r.Id, r.VersionId, r.Path, r.Code))],
            [.. rows.Where(r => r.RenamedToId != 0).Select(r => new KeptRename(r.Id, r.RenamedToId, r.IsGlobal))]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellBindingOfVersion>> ListCellBindingsAsync(int sourceVersionId, int targetVersionId, CancellationToken ct)
        => await (
                from b in db.CellSourceBindings.AsNoTracking()
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                join t in db.TableDefs.AsNoTracking() on b.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where b.IsActive && m.IsActive && (s.TemplateVersionId == sourceVersionId || s.TemplateVersionId == targetVersionId)
                select new CellBindingOfVersion(s.TemplateVersionId, b.ColumnDefId, b.RowKey, b.Id, b.TableDefId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, long>> CountTypedNumbersInDoubtAsync(
        int projectId, int fromPeriodKey, IReadOnlyCollection<TypedNumberEntry> entries, IReadOnlyCollection<NewlyBoundCell> bound, bool yearTarget,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(bound);
        if (entries.Count == 0)
        {
            return new Dictionary<int, long>();
        }

        using var timeout = ExtendTimeout();
        var asked = JsonSerializer.Serialize(
            entries.Select(e => new { j = e.EntryColumnId, s = e.SourceColumnId, t = e.TargetColumnId, d = e.InDoubt }));
        var rows = await db.Database
            .SqlQueryRaw<TypedNumbersRow>(
                TypedNumbersInDoubtSql,
                new SqlParameter("@projectId", projectId),
                new SqlParameter("@fromPeriodKey", fromPeriodKey),
                new SqlParameter("@entries", System.Data.SqlDbType.NVarChar, -1) { Value = asked },
                new SqlParameter("@bindings", System.Data.SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(bound.Select(b => new { s = b.SourceColumnId, r = b.RowKey, m = b.Month })),
                },
                new SqlParameter("@yearTarget", yearTarget),
                new SqlParameter("@allVersions", monthRouter?.AllVersions ?? false),
                TemplateParameter(),
                PrimaryParameter())
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.ColumnDefId, r => r.Numbers);
    }
}
