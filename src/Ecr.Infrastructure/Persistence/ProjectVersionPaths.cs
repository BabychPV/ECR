using System.Data;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F187: the kept moves of projects (<c>aud.StructureChange</c>, <see cref="VersionPathRecord"/>) and what they say about the entries of the journal. The
/// beginnings of the records of a project are read once, until <see cref="ReadAgain"/>; their pairs, up to 700 KB each, only for the moves that matter, and once.
/// </summary>
/// <remarks>
/// One command for a project that has no record. With one: the beginnings, the versions of the template with the number of renames, the pairs, and the columns of
/// the asked tables on every version - four commands, however long the path is.
/// </remarks>
/// <param name="db">Context.</param>
internal sealed class ProjectVersionPaths(EcrDbContext db) : IProjectVersionPath
{
    /// <summary>
    /// <c>IX_StructureChange_Entity (EntityType, EntityId, ChangedAt)</c>, then the beginning of the text by the key (<see cref="VersionPathRecord.HeadLength"/>).
    /// </summary>
    internal const string HeadsSql = """
        SELECT s.Id, s.EntityId AS ProjectId, s.ChangedAt, LEFT(s.NewJson, @length) AS Head
          FROM (SELECT DISTINCT CAST(j.[value] AS int) AS ProjectId FROM OPENJSON(@projects) AS j) AS p
         INNER LOOP JOIN aud.StructureChange AS s WITH (FORCESEEK) ON s.EntityType = @type AND s.EntityId = p.ProjectId
        """;

    /// <summary>The whole text of some records, by the key.</summary>
    internal const string PairsSql = """
        SELECT s.Id, s.NewJson
          FROM OPENJSON(@moves) WITH (Id bigint '$.i', ChangedAt datetime2(3) '$.t') AS m
         INNER LOOP JOIN aud.StructureChange AS s WITH (FORCESEEK) ON s.ChangedAt = m.ChangedAt AND s.Id = m.Id;
        """;

    /// <summary>
    /// The versions of the templates of the asked tables, the number of renames of the project in each template, and which version each asked table is of
    /// (<c>TableId</c>; without one the line is about the version alone).
    /// </summary>
    internal const string VersionsSql = """
        DECLARE @asked TABLE (TableId int NOT NULL PRIMARY KEY, VersionId int NOT NULL, TemplateId int NOT NULL);
        INSERT @asked (TableId, VersionId, TemplateId)
        SELECT t.Id, v.Id, v.TemplateId
          FROM (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON(@tables) AS j) AS a
          JOIN cfg.TableDef AS t ON t.Id = a.Id
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId;
        DECLARE @count TABLE (TemplateId int NOT NULL PRIMARY KEY, Renames int NOT NULL);
        INSERT @count (TemplateId, Renames)
        SELECT v.TemplateId, COUNT(*)
          FROM cfg.ColumnRenameProject AS r
          JOIN cfg.ColumnDef AS c ON c.Id = r.FromColumnDefId
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
         WHERE r.ProjectId = @projectId
         GROUP BY v.TemplateId;
        SELECT v.TemplateId, v.Id AS VersionId, CAST(v.Layout AS int) AS Layout, ISNULL(n.Renames, 0) AS Renames, a.TableId
          FROM cfg.TemplateVersion AS v
          LEFT JOIN @count AS n ON n.TemplateId = v.TemplateId
          LEFT JOIN @asked AS a ON a.VersionId = v.Id
         WHERE v.TemplateId IN (SELECT q.TemplateId FROM @asked AS q);
        """;

    /// <summary>The columns of the tables, and, where a path begins with the first version, those of the same tables on the versions named beside it.</summary>
    internal const string ColumnsSql = """
        DECLARE @known TABLE (TableId int NOT NULL PRIMARY KEY);
        INSERT @known (TableId) SELECT DISTINCT CAST(j.[value] AS int) FROM OPENJSON(@tables) AS j;
        INSERT @known (TableId)
        SELECT DISTINCT t.Id
          FROM OPENJSON(@older) WITH (FirstId int '$.f', VersionId int '$.v') AS o
          JOIN cfg.SheetDef AS fs ON fs.TemplateVersionId = o.FirstId
          JOIN cfg.TableDef AS ft ON ft.SheetDefId = fs.Id AND EXISTS (SELECT 1 FROM @known AS k WHERE k.TableId = ft.Id)
          JOIN cfg.SheetDef AS s ON s.TemplateVersionId = o.VersionId AND s.Code = fs.Code
          JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = ft.Code
         WHERE NOT EXISTS (SELECT 1 FROM @known AS k WHERE k.TableId = t.Id);
        SELECT c.Id, c.TableDefId AS TableId, s.TemplateVersionId AS VersionId, CONCAT(s.Code, N'/', t.Code) AS TablePath, c.Code
          FROM @known AS k
          JOIN cfg.TableDef AS t ON t.Id = k.TableId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id;
        """;

    private const int YearLayout = (int)TemplateLayout.YearWithMonthColumns;

    /// <summary>The beginnings of the records.</summary>
    private readonly Dictionary<int, List<KeptMove>> _moves = [];

    /// <summary>The records that were read whole: they never change. <c>null</c> - one that cannot be read.</summary>
    private readonly Dictionary<long, VersionPathRecord?> _whole = [];

    /// <summary>Another move may have ended since: the next question looks for it.</summary>
    public void ReadAgain() => _moves.Clear();

    /// <summary>The newest kept move of a project; <c>null</c> - none. The projects of a batch are read together.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="batch">The projects the caller will ask for.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<long?> LastMoveAsync(int projectId, IEnumerable<int> batch, CancellationToken ct)
    {
        await ReadAsync(batch.Append(projectId), again: false, ct).ConfigureAwait(false);
        return _moves[projectId] is [.., var last] ? last.Id : null;
    }

    /// <summary>What the kept moves say about the entries of the tables; <c>null</c> - nothing, the kept renames decide alone.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="tableIds">Tables of today.</param>
    /// <param name="oldest">
    /// The time of the oldest entry the caller has, asked for only when there is a path: the moves that ended before it are not read. <c>null</c> - any entry.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<EntriesOfPath?> OfTablesAsync(
        int projectId, IReadOnlyCollection<int> tableIds, Func<Task<DateTime?>>? oldest, CancellationToken ct)
    {
        await ReadAsync([projectId], again: false, ct).ConfigureAwait(false);
        if (tableIds.Count == 0 || _moves[projectId].Count == 0)
        {
            return null;
        }

        var versions = await VersionsAsync(projectId, tableIds, ct).ConfigureAwait(false);
        var since = default(DateTime?);
        var isAsked = oldest is null;
        var paths = new List<(VersionPath Path, int VersionId, HashSet<int> Older, bool IsWhole)>();
        foreach (var template in versions.GroupBy(v => v.TemplateId))
        {
            var renames = template.First().Renames;
            if (VersionPath.Of(_moves[projectId], template.Key, renames) is not { } path || (renames == 0 && !path.ChangesColumns))
            {
                continue;
            }

            if (!isAsked)
            {
                (since, isAsked) = (await oldest!().ConfigureAwait(false) ?? DateTime.MaxValue, true);
            }

            if (await WholeAsync(projectId, template.Key, renames, since, ct).ConfigureAwait(false) is not { } whole)
            {
                continue;
            }

            path = whole;
            var layouts = template.Select(v => (v.VersionId, v.Layout)).Distinct().ToDictionary(v => v.VersionId, v => v.Layout);
            HashSet<int> older = path.FromTheBeginning && layouts.TryGetValue(path.First, out var layout)
                ? [.. layouts.Where(v => v.Key != path.First && v.Value == layout).Select(v => v.Key)]
                : [];
            paths.AddRange(template.Where(v => v.TableId is not null).Select(v => v.VersionId).Distinct()
                .Select(version => (path, version, older, IsWhole(path, layouts))));
        }

        if (paths.Count == 0)
        {
            return null;
        }

        var ofVersion = versions.Where(v => v.TableId is not null).ToLookup(v => v.VersionId, v => v.TableId!.Value);
        var tables = paths.SelectMany(p => p.Path.TablesOf(ofVersion[p.VersionId])).ToHashSet();
        var columns = await db.Database
            .SqlQueryRaw<ColumnOfPath>(
                ColumnsSql,
                Json("@tables", tables),
                Json("@older", paths.SelectMany(p => p.Older.Select(v => new { f = p.Path.First, v })).Distinct()))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var stretches = paths.Select(p => (p.IsWhole, Of: p.Path.Of(columns, p.VersionId, p.Older))).Where(p => p.Of.Count > 0).ToList();

        // Each of the versions has the months of its own, so a table of a version no path ends with leaves the others as they are.
        return stretches.Count == 0
            ? null
            : new EntriesOfPath(
                [.. stretches.SelectMany(s => s.Of)], columns.ToDictionary(c => c.Id, c => c.Code), stretches.Count == paths.Count && stretches.TrueForAll(s => s.IsWhole),
                paths.Max(p => p.Path.KnownSince));
    }

    /// <summary>The path with the pairs of the moves that matter; <c>null</c> - none that holds until today.</summary>
    private async Task<VersionPath?> WholeAsync(int projectId, int templateId, int renames, DateTime? oldest, CancellationToken ct)
    {
        while (VersionPath.Of(_moves[projectId], templateId, renames, oldest) is { } path)
        {
            var missing = path.Needed.Where(m => !m.HasPairs).Select(m => m.Id).ToHashSet();
            if (missing.Count == 0)
            {
                return path;
            }

            // By the time in the journal: the path may have moved one that is dated before the move it follows.
            var unread = _moves[projectId].Where(m => missing.Contains(m.Id) && !_whole.ContainsKey(m.Id)).ToList();
            if (unread.Count > 0)
            {
                var rows = await db.Database
                    .SqlQueryRaw<PairsRow>(PairsSql, Json("@moves", unread.Select(m => new { i = m.Id, t = EntriesUnderCodesOfToday.TimeOf(m.At) })))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                var texts = rows.ToDictionary(r => r.Id, r => r.NewJson);
                foreach (var move in unread)
                {
                    _whole[move.Id] = VersionPathRecord.Read(texts.GetValueOrDefault(move.Id));
                }
            }

            // ⛔ One that cannot be read is a gap, not a move that never was.
            var gap = _moves[projectId].FindLastIndex(m => missing.Contains(m.Id) && _whole[m.Id] is null);
            _moves[projectId] =
            [
                .. _moves[projectId].Skip(gap + 1).Select(m => missing.Contains(m.Id) ? m with { Record = _whole[m.Id]!, HasPairs = true } : m),
            ];
        }

        return null;
    }

    /// <summary>
    /// Whether an entry that names a column of today's version may belong to another one, for some project. The projects of a batch are read together.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="batch">The projects the caller will ask for.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> MayReturnAsync(int projectId, IEnumerable<int> batch, CancellationToken ct)
    {
        await ReadAsync(batch.Append(projectId), again: false, ct).ConfigureAwait(false);
        return _moves[projectId].GroupBy(m => m.Record.TemplateId)
            .Any(t => VersionPath.Of(t, t.Key, t.MaxBy(m => m.Id)!.Record.RenameCount)?.MayReturn == true);
    }

    /// <inheritdoc />
    public async Task<VersionPathStart> ReadStartAsync(int projectId, int versionId, CancellationToken ct)
    {
        // Asked before the locks and again under them: another move may have ended meanwhile.
        await ReadAsync([projectId], again: true, ct).ConfigureAwait(false);
        var state = await db.Database
            .SqlQuery<StateRow>($"""
                SELECT v.TemplateId, v.Version, CAST(v.Layout AS int) AS Layout,
                       CAST(CASE WHEN EXISTS (SELECT 1 FROM cfg.TemplateVersion AS o WHERE o.TemplateId = v.TemplateId AND o.Layout <> {YearLayout}) THEN 1 ELSE 0 END AS bit) AS HasCopies,
                       CAST(CASE WHEN EXISTS (SELECT 1
                                                FROM cfg.ColumnRename AS r
                                                JOIN cfg.ColumnDef AS c ON c.Id = r.FromColumnDefId
                                                JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                                                JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                                                JOIN cfg.TemplateVersion AS o ON o.Id = s.TemplateVersionId
                                               WHERE r.IsLegacyGlobal = 1 AND o.TemplateId = v.TemplateId) THEN 1 ELSE 0 END AS bit) AS HasOldRenames
                  FROM cfg.TemplateVersion AS v
                 WHERE v.Id = {versionId}
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false);
        var renames = await CountRenamesAsync(projectId, state.TemplateId, ct).ConfigureAwait(false);
        var since = VersionPath.SinceOf(_moves[projectId], state.TemplateId, versionId, renames, state.HasOldRenames);

        // The columns were known by their codes until the first version of the path. Months put into columns before it only the event of that move explains.
        var first = since == DateTime.MinValue ? versionId
            : since is not null && VersionPath.Of(_moves[projectId], state.TemplateId, renames) is { FromTheBeginning: true } path ? path.First
            : (int?)null;
        var layout = first is null || first == versionId
            ? state.Layout
            : await db.TemplateVersions.Where(v => v.Id == first).Select(v => (int)v.Layout).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new VersionPathStart(state.TemplateId, since, state.Version, first is not null && (layout != YearLayout || !state.HasCopies));
    }

    /// <inheritdoc />
    public Task<int> CountRenamesAsync(int projectId, int templateId, CancellationToken ct)
        => (from r in db.Set<Ecr.Domain.Entities.Configuration.ColumnRenameProject>()
            where r.ProjectId == projectId
            join c in db.ColumnDefs on r.FromColumnDefId equals c.Id
            join t in db.TableDefs on c.TableDefId equals t.Id
            join s in db.SheetDefs on t.SheetDefId equals s.Id
            join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
            where v.TemplateId == templateId
            select r).CountAsync(ct);

    /// <summary>
    /// The path leaves nothing to the older rules. Before the first version of a year layout there may have been one with a copy for each month: where its
    /// months went only the event of that move says.
    /// </summary>
    private static bool IsWhole(VersionPath path, Dictionary<int, int> layouts)
        => path.FromTheBeginning && layouts.TryGetValue(path.First, out var layout)
           && (layout != YearLayout || !layouts.ContainsValue((int)TemplateLayout.PerMonthCopies));

    private async Task ReadAsync(IEnumerable<int> projectIds, bool again, CancellationToken ct)
    {
        var missing = projectIds.Where(id => again || !_moves.ContainsKey(id)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var rows = await db.Database
            .SqlQueryRaw<MoveRow>(
                HeadsSql,
                Json("@projects", missing),
                new SqlParameter("@type", SqlDbType.NVarChar, 64) { Value = VersionPathRecord.EntityType },
                new SqlParameter("@length", SqlDbType.Int) { Value = VersionPathRecord.HeadLength })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byProject = rows.ToLookup(r => r.ProjectId);
        foreach (var id in missing)
        {
            var moves = new List<KeptMove>();
            foreach (var row in byProject[id].OrderBy(r => r.Id))
            {
                if (VersionPathRecord.ReadHead(row.Head) is { } head)
                {
                    moves.Add(new KeptMove(row.Id, DateTime.SpecifyKind(row.ChangedAt, DateTimeKind.Utc), head.Record)
                    {
                        HasPairs = false, ChangesColumns = head.ChangesColumns,
                    });
                }
                else
                {
                    // ⛔ One that cannot be read is a gap, not a move that never was.
                    moves.Clear();
                }
            }

            _moves[id] = moves;
        }
    }

    private Task<List<VersionRow>> VersionsAsync(int projectId, IReadOnlyCollection<int> tableIds, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<VersionRow>(VersionsSql, Json("@tables", tableIds), new SqlParameter("@projectId", SqlDbType.Int) { Value = projectId })
            .ToListAsync(ct);

    private static SqlParameter Json<T>(string name, IEnumerable<T> values) => new(name, SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(values) };

    /// <summary>A line of <see cref="HeadsSql"/>.</summary>
    internal sealed class MoveRow
    {
        public long Id { get; init; }

        public int ProjectId { get; init; }

        public DateTime ChangedAt { get; init; }

        public string? Head { get; init; }
    }

    /// <summary>A line of <see cref="PairsSql"/>.</summary>
    internal sealed class PairsRow
    {
        public long Id { get; init; }

        public string? NewJson { get; init; }
    }

    /// <summary>A line of <see cref="VersionsSql"/>.</summary>
    internal sealed class VersionRow
    {
        public int TemplateId { get; init; }

        public int VersionId { get; init; }

        public int Layout { get; init; }

        public int Renames { get; init; }

        public int? TableId { get; init; }
    }

    internal sealed class StateRow
    {
        public int TemplateId { get; init; }

        public string Version { get; init; } = string.Empty;

        public int Layout { get; init; }

        public bool HasCopies { get; init; }

        public bool HasOldRenames { get; init; }
    }
}

/// <summary>What the kept moves of a project say about the entries of some tables.</summary>
/// <param name="Stretches">Whose entries belong where, by time and month.</param>
/// <param name="Codes">The code of each column.</param>
/// <param name="IsWhole">Nothing is left to the kept renames.</param>
/// <param name="KnownSince">It holds for entries from this moment on; the smallest time - for all.</param>
internal sealed record EntriesOfPath(IReadOnlyList<Stretch> Stretches, IReadOnlyDictionary<int, string> Codes, bool IsWhole, DateTime KnownSince);
