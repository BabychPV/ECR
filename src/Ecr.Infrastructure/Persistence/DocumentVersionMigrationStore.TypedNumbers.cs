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
    /// The cells with a typed number that is in doubt and that no certain entry has replaced by a later number. A later one that EMPTIED its cell does not
    /// count: this cell holds a number, so it was another one. A number the project has left behind on another version can no longer be lost: the cell
    /// has to hold something.
    /// </summary>
    /// <remarks>
    /// The last entry of a column is the one with the highest <c>Id</c>, as in <c>IntegrationCellPatcher.ManualCellsSql</c>. The index of the journal is
    /// read once for each document; only the last entries in doubt, and the later certain ones of the same cell, are looked up in the table. ⛔ The time of
    /// an entry has the type of the journal, which is divided by it: with another precision every look-up opens all months. The cell is
    /// looked for in both versions: a move that was interrupted has put a part of the rows into the other one.
    /// </remarks>
    internal const string TypedNumbersInDoubtSql = $"""
        DECLARE @entry TABLE (EntryId int NOT NULL, SourceId int NOT NULL, TargetId int NULL, InDoubt bit NOT NULL, PRIMARY KEY (EntryId, SourceId));
        INSERT INTO @entry (EntryId, SourceId, TargetId, InDoubt)
        SELECT e.j, e.s, e.t, e.d FROM OPENJSON(@entries) WITH (j int, s int, t int, d bit) AS e;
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
        DECLARE @typed TABLE (RowId bigint NOT NULL, SourceId int NOT NULL, TargetId int NULL, LastId bigint NOT NULL, PeriodKey int NOT NULL,
                              PRIMARY KEY (RowId, SourceId, LastId));
        INSERT INTO @typed (RowId, SourceId, TargetId, LastId, PeriodKey)
        SELECT l.RowId, e.SourceId, e.TargetId, l.LastId, c.PeriodKey
          FROM @last AS l
         INNER HASH JOIN @entry AS e ON e.EntryId = l.ColumnDefId AND e.InDoubt = 1
         INNER LOOP JOIN aud.CellChange AS c ON c.ChangedAt = l.ChangedAt AND c.Id = l.LastId
         WHERE c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND DATALENGTH(c.NewValue) > 0 AND c.PeriodKey >= @fromPeriodKey
        OPTION (RECOMPILE);
        DECLARE @replaced TABLE (RowId bigint NOT NULL, SourceId int NOT NULL, LastId bigint NOT NULL, PRIMARY KEY (RowId, SourceId, LastId));
        INSERT INTO @replaced (RowId, SourceId, LastId)
        SELECT DISTINCT o.RowId, o.SourceId, o.LastId
          FROM @typed AS o
         INNER HASH JOIN @last AS l ON l.RowId = o.RowId AND l.LastId > o.LastId
         INNER HASH JOIN @entry AS e ON e.EntryId = l.ColumnDefId AND e.SourceId = o.SourceId AND e.InDoubt = 0
         INNER LOOP JOIN aud.CellChange AS c ON c.ChangedAt = l.ChangedAt AND c.Id = l.LastId
         WHERE DATALENGTH(c.NewValue) > 0
        OPTION (RECOMPILE);
        SELECT n.SourceId AS ColumnDefId, COUNT_BIG(*) AS Numbers
          FROM (SELECT DISTINCT o.RowId, o.SourceId
                  FROM @typed AS o
                 WHERE EXISTS (SELECT 1 FROM doc.TableRow AS r WHERE r.PeriodKey = o.PeriodKey AND r.Id = o.RowId AND r.IsDeleted = 0)
                   AND EXISTS (SELECT 1 FROM doc.CellValue AS v
                                WHERE v.PeriodKey = o.PeriodKey AND v.TableRowId = o.RowId AND v.ColumnDefId IN (o.SourceId, o.TargetId)
                                  AND v.IsEmpty = 0)
                   AND NOT EXISTS (SELECT 1 FROM @replaced AS p WHERE p.RowId = o.RowId AND p.SourceId = o.SourceId AND p.LastId = o.LastId)) AS n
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
    public async Task<IReadOnlyDictionary<int, long>> CountTypedNumbersInDoubtAsync(
        int projectId, int fromPeriodKey, IReadOnlyCollection<TypedNumberEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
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
                TemplateParameter(),
                PrimaryParameter())
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.ColumnDefId, r => r.Numbers);
    }
}
