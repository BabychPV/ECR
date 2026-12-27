// src/Ecr.Infrastructure/Persistence/EntriesUnderCodesOfToday.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Caching;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A column of the version of today.</summary>
/// <param name="Code">Its code.</param>
/// <param name="Month">Its month; <c>null</c> - not a column of a month.</param>
internal sealed record ColumnOfToday(string Code, int? Month);

/// <summary>
/// Under which column of today the entries of the journal count that were written on another version of the template: by the kept renames
/// (<see cref="ColumnPathMapper"/>, F183) and, after a move from "a copy for each month" to months in columns, by the month of the entry (F188). Lives as
/// long as its owner; the moves of a project are remembered beyond it (<see cref="MonthMoveMemory"/>).
/// </summary>
/// <remarks>
/// The move keeps its map (old column, month, new column) in its own security event, in the transaction that switches the version. The table has no
/// index by event type, so the reading is a range of its key that starts at the first year version of the templates of the project: a move to
/// it cannot be older. ⛔ When there is no such event, or its text cannot be read, nobody knows which column a number was typed into. Then it is
/// held where it may stand: rather kept than replaced without a word.
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="memory">Answers kept for the process; <c>null</c> - only for this instance.</param>
/// <param name="known">The moves, when the caller knows them.</param>
internal sealed class EntriesUnderCodesOfToday(
    EcrDbContext db, MonthMoveMemory? memory = null, IReadOnlyList<MonthMove>? known = null)
{
    internal const string None = "[]";

    /// <summary>The times and months of a stay in <c>@renamed</c>, for the <c>WITH</c> of <c>OPENJSON</c>.</summary>
    internal const string StayColumnsSql =
        "Visit int '$.v', FromTime datetime2(3) '$.f', ToTime datetime2(3) '$.t', FirstKey int '$.k', LastKey int '$.l'";

    /// <summary>The same, always with a value: a line without a stay is one for all times and months.</summary>
    internal const string StayValuesSql =
        "ISNULL(j.Visit, 0), ISNULL(j.FromTime, '0001-01-01'), ISNULL(j.ToTime, '9999-12-31T23:59:59.999'), ISNULL(j.FirstKey, 0), ISNULL(j.LastKey, 2147483647)";

    /// <summary>The columns of a table that keeps them.</summary>
    internal const string StayTableSql =
        "Visit int NOT NULL, FromTime datetime2(3) NOT NULL, ToTime datetime2(3) NOT NULL, FirstKey int NOT NULL, LastKey int NOT NULL";

    /// <summary>
    /// Whether an entry of the journal (<c>c</c>) of a row (<c>r</c>) falls under a line (<c>b</c>); the month is asked of the row, as the index of the
    /// journal has none. The stays of a column do not overlap; an entry without a line counts under
    /// the code of its own column.
    /// </summary>
    internal const string CoversSql =
        "b.ColumnDefId = c.ColumnDefId AND c.ChangedAt >= b.FromTime AND c.ChangedAt < b.ToTime AND r.PeriodKey BETWEEN b.FirstKey AND b.LastKey";

    /// <summary>The maps of the moves of a project to months in columns, of all or of those since <c>@after</c>; a line of zeros says that there was such a move, also when it had no map.</summary>
    internal const string MonthMovesSql = $"""
        DECLARE @since datetime2(3) = @after;
        IF @since IS NULL
            SET @since = (SELECT DATEADD(day, -1, MIN(v.CreatedAt))
               FROM cfg.TemplateVersion AS v
              WHERE v.Layout = 1
                AND EXISTS (SELECT 1 FROM cfg.TemplateVersion AS former WHERE former.TemplateId = v.TemplateId AND former.Layout = 0)
                AND v.TemplateId IN (SELECT d.TemplateId FROM doc.Document AS d WHERE d.ProjectId = @projectId AND d.TemplateId IS NOT NULL
                                     UNION
                                     SELECT pv.TemplateId FROM doc.Project AS p JOIN cfg.TemplateVersion AS pv ON pv.Id = p.TemplateVersionId
                                      WHERE p.Id = @projectId));
        DECLARE @move TABLE (DetailsJson nvarchar(max) NOT NULL);
        INSERT INTO @move (DetailsJson)
        SELECT e.DetailsJson
          FROM aud.SecurityEvent AS e
         WHERE e.ChangedAt >= @since AND e.EventType = N'{MigrateDocumentVersionHandler.EventType}'
           AND CASE WHEN ISJSON(e.DetailsJson) = 1 THEN TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.projectId')) END = @projectId;
        SELECT j.ColumnDefId, j.[Month], j.MonthColumnId
          FROM @move AS m
         CROSS APPLY OPENJSON(m.DetailsJson, '$.monthColumns') WITH (ColumnDefId int '$.o', [Month] int '$.m', MonthColumnId int '$.n') AS j
         WHERE j.ColumnDefId IS NOT NULL AND j.[Month] BETWEEN 1 AND 12 AND j.MonthColumnId IS NOT NULL
        UNION
        SELECT 0, 0, 0
         WHERE EXISTS (SELECT 1
                         FROM @move AS m
                         JOIN cfg.TemplateVersion AS f ON f.Id = TRY_CONVERT(int, JSON_VALUE(m.DetailsJson, '$.fromVersionId')) AND f.Layout = 0
                         JOIN cfg.TemplateVersion AS t ON t.Id = TRY_CONVERT(int, JSON_VALUE(m.DetailsJson, '$.toVersionId')) AND t.Layout = 1);
        """;

    /// <summary>The map of a move that is not committed yet, in the form of the event.</summary>
    /// <param name="columns">Its pairs.</param>
    internal static IReadOnlyList<MonthMove> MovesOf(IReadOnlyCollection<VersionMigrationMonthColumn> columns)
        => [new MonthMove(0, 0, 0), .. columns.Select(c => new MonthMove(c.SourceColumnDefId, c.MonthNumber, c.TargetColumnDefId))];

    private readonly ColumnPathMapper _paths = new(db);
    private readonly ProjectVersionPaths _versionPaths = new(db);
    private readonly Dictionary<int, MonthMovesRead> _read = [];

    /// <summary>
    /// How far behind the remembered answer the events are read again: a move is seen only when its transaction ends, later than the time in its event,
    /// and the clocks of two servers differ.
    /// </summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromDays(1);

    /// <summary>The columns of other versions whose code does not say which column they are today, as the <c>@renamed</c> of the queries of the journal.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="documentId">A document of it.</param>
    /// <param name="tableIds">Tables of today.</param>
    /// <param name="today">Their columns, or some of them.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// JSON: <c>c</c> column of the entry, <c>n</c> code of today (none - the column is no more), <c>d</c> not certain, <c>m</c> only in this month. Where the
    /// moves of the project are kept (F187), an entry also has its place among the stays of the project on that version: <c>v</c> number of the stay, <c>f</c> and
    /// <c>t</c> its time, <c>k</c> and <c>l</c> its months. An entry outside of every stay counts under the code of its own column.
    /// </returns>
    public async Task<string> OfTablesAsync(
        int projectId, long documentId, IReadOnlyCollection<int> tableIds, IReadOnlyDictionary<int, ColumnOfToday> today, CancellationToken ct)
        => (await OfTablesSinceAsync(projectId, documentId, tableIds, today, null, ct).ConfigureAwait(false)).Lines;

    /// <summary>
    /// The same for entries that are not older than <paramref name="oldest"/>: the moves that ended before it are not read (up to 700 KB each).
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="documentId">A document of it.</param>
    /// <param name="tableIds">Tables of today.</param>
    /// <param name="today">Their columns, or some of them.</param>
    /// <param name="oldest">The time of the oldest entry the caller has; <c>null</c> - any.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lines, and since when they hold; the smallest time - for all entries.</returns>
    public async Task<(string Lines, DateTime Since)> OfTablesSinceAsync(
        int projectId, long documentId, IReadOnlyCollection<int> tableIds, IReadOnlyDictionary<int, ColumnOfToday> today, DateTime? oldest, CancellationToken ct)
    {
        var path = await _versionPaths
            .OfTablesAsync(projectId, tableIds, oldest is null ? null : () => Task.FromResult(oldest), ct).ConfigureAwait(false);
        List<EntryLine> others = path?.IsWhole == true
            ? []
            : (await OfRenamesAsync(projectId, documentId, tableIds, today, ct).ConfigureAwait(false))
                .ConvertAll(e => new EntryLine(e.Id, e.Column is { } id ? today[id].Code : null, e.Doubt, e.Month));
        var lines = path is null ? others : OfStays(path, others, today);
        return (Text(lines), path?.KnownSince ?? DateTime.MinValue);
    }

    /// <summary>
    /// The entries of one column of today, by the kept moves; <c>null</c> - the moves say nothing, the kept renames decide alone.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="tableId">Table of today.</param>
    /// <param name="columnId">Its column.</param>
    /// <param name="lineage">The column in the other versions by the kept renames.</param>
    /// <param name="ofMonths">The former columns with a copy for each month, asked for only when they matter.</param>
    /// <param name="oldest">The time of the oldest entry of the row, asked for only when there are moves to read.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<EntryLine>?> OfColumnAsync(
        int projectId, int tableId, int columnId, Lineage lineage, Func<Task<IReadOnlyList<EntryOfMonth>>> ofMonths,
        Func<Task<DateTime?>> oldest, CancellationToken ct)
    {
        if (await _versionPaths.OfTablesAsync(projectId, [tableId], oldest, ct).ConfigureAwait(false) is not { } path)
        {
            return null;
        }

        var lines = path.Stretches
            .SelectMany(s => s.Places.Where(p => p.ColumnId == columnId).Select(p => LineOf(s, null, p.Doubt, p.Month)))
            .ToList();
        if (path.IsWhole)
        {
            return lines;
        }

        var byColumn = path.Stretches.ToLookup(s => s.ColumnId);
        var others = lineage.Linked.Union(lineage.Doubtful).Append(columnId).Distinct()
            .Select(id => new EntryLine(id, null, id != columnId && lineage.Doubtful.Contains(id), null))
            .Concat((await ofMonths().ConfigureAwait(false)).Select(e => new EntryLine(e.Id, null, e.Doubt, e.Month)));
        lines.AddRange(others.SelectMany(o => GapsOf([.. byColumn[o.C]])
            .Select(g => o with { V = g is null ? null : 1, F = g?.F, T = g?.T, K = g?.K, L = g?.L })));
        return lines;
    }

    /// <summary>The lines as the queries of the journal read them.</summary>
    /// <param name="lines">Lines.</param>
    internal static string Text(List<EntryLine> lines) => lines.Count == 0 ? None : JsonSerializer.Serialize(lines, WithoutNulls);

    private static readonly JsonSerializerOptions WithoutNulls = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>By the kept renames and the events of the moves alone.</summary>
    private async Task<List<(int Id, int? Column, bool Doubt, int? Month)>> OfRenamesAsync(
        int projectId, long documentId, IReadOnlyCollection<int> tableIds, IReadOnlyDictionary<int, ColumnOfToday> today, CancellationToken ct)
    {
        var lineage = await _paths.LineageInDoubtAsync(today.Keys.ToList(), documentId, ct).ConfigureAwait(false);
        var byMonth = await OfMonthsAsync(projectId, documentId, tableIds, today, lineage.ByColumn, ct).ConfigureAwait(false);
        var monthly = byMonth.Select(e => e.Id).ToHashSet();
        return
        [
            .. lineage.ByColumn
                .SelectMany(p => p.Value.Linked.Union(p.Value.Doubtful)
                    .Select(id => (Id: id, Column: p.Key, today[p.Key].Code, Doubt: monthly.Contains(id) || p.Value.Doubtful.Contains(id))))
                .Where(c => (monthly.Contains(c.Id) || lineage.Codes.ContainsKey(c.Id)) && !today.ContainsKey(c.Id))
                .GroupBy(c => c.Id)
                .Where(g => g.Count() > 1 || g.Any(c => c.Doubt || !string.Equals(lineage.Codes[c.Id], c.Code, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(g => g)
                .Select(c => (c.Id, (int?)c.Column, c.Doubt, (int?)null)),
            .. lineage.Others.Where(id => !today.ContainsKey(id) && !monthly.Contains(id)).Select(id => (id, (int?)null, false, (int?)null)),
            .. byMonth.Select(e => (e.Id, (int?)e.Column, e.Doubt, (int?)e.Month)),
        ];
    }

    /// <summary>
    /// The stays, and between them what the kept renames say. A column whose entries all count under its own code is left out: so do those without a line.
    /// </summary>
    private static List<EntryLine> OfStays(EntriesOfPath path, List<EntryLine> others, IReadOnlyDictionary<int, ColumnOfToday> today)
    {
        var byColumn = path.Stretches.ToLookup(s => s.ColumnId);
        var elsewhere = others.ToLookup(o => o.C);
        var lines = others.Where(o => !byColumn.Contains(o.C)).ToList();
        foreach (var column in byColumn)
        {
            var stays = column.ToList();
            var own = path.Codes[column.Key];
            if (!elsewhere.Contains(column.Key)
                && stays.TrueForAll(s => s.Places.All(p => !p.Doubt && string.Equals(CodeOf(p), own, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            var number = 0;
            foreach (var stay in stays)
            {
                number++;
                lines.AddRange(stay.Places.Select(p => LineOf(stay, CodeOf(p), p.Doubt, p.Month) with { V = number }));
            }

            foreach (var gap in GapsOf(stays).OfType<EntryLine>())
            {
                number++;
                lines.AddRange(elsewhere[column.Key].Select(o => gap with { C = o.C, N = o.N, D = o.D, M = o.M, V = number }));
            }
        }

        return lines;

        string? CodeOf(PlaceOfToday place) => place.ColumnId is { } id && today.TryGetValue(id, out var found) ? found.Code : null;
    }

    /// <summary>The times and months no stay on the version of a column covers; <c>null</c> - all of them, there is no stay.</summary>
    private static List<EntryLine?> GapsOf(List<Stretch> stays)
    {
        if (stays.Count == 0)
        {
            return [null];
        }

        var gaps = new List<EntryLine?>();
        var next = 0;
        foreach (var months in stays.Select(s => (s.FirstKey, s.LastKey)).Distinct().OrderBy(m => m.FirstKey))
        {
            if (months.FirstKey > next)
            {
                gaps.Add(Gap(DateTime.MinValue, DateTime.MaxValue, next, months.FirstKey - 1));
            }

            next = months.LastKey == int.MaxValue ? int.MaxValue : months.LastKey + 1;
            var from = DateTime.MinValue;
            foreach (var stay in stays.Where(s => s.FirstKey == months.FirstKey).OrderBy(s => s.From))
            {
                if (stay.From > from)
                {
                    gaps.Add(Gap(from, stay.From, months.FirstKey, months.LastKey));
                }

                from = stay.To;
            }

            if (from < DateTime.MaxValue)
            {
                gaps.Add(Gap(from, DateTime.MaxValue, months.FirstKey, months.LastKey));
            }
        }

        if (next < int.MaxValue)
        {
            gaps.Add(Gap(DateTime.MinValue, DateTime.MaxValue, next, int.MaxValue));
        }

        return gaps;

        static EntryLine Gap(DateTime from, DateTime to, int first, int last) => new(0, null, false, null, 0, TimeOf(from), TimeOf(to), first, last);
    }

    private static EntryLine LineOf(Stretch stay, string? code, bool doubt, int? month)
        => new(stay.ColumnId, code, doubt, month, 1, TimeOf(stay.From), TimeOf(stay.To), stay.FirstKey, stay.LastKey);

    internal static string TimeOf(DateTime moment) => moment.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>A line of <c>@renamed</c>; the names are those of <see cref="OfTablesAsync"/>.</summary>
    internal sealed record EntryLine(
        int C, string? N, bool D, int? M, int? V = null, string? F = null, string? T = null, int? K = null, int? L = null);

    /// <summary>The columns of versions with a copy for each month whose entries of one month belong to a month column of today.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="documentId">A document of it.</param>
    /// <param name="tableIds">Tables of today.</param>
    /// <param name="today">Columns of today.</param>
    /// <param name="lineage">Their ids in the other versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<EntryOfMonth>> OfMonthsAsync(
        int projectId, long documentId, IReadOnlyCollection<int> tableIds, IReadOnlyDictionary<int, ColumnOfToday> today,
        IReadOnlyDictionary<int, Lineage> lineage, CancellationToken ct)
    {
        var months = today.Where(c => c.Value.Month is not null).ToDictionary(c => c.Key, c => c.Value);
        if (months.Count == 0)
        {
            return [];
        }

        var moves = known ?? await MovesAsync(projectId, ct).ConfigureAwait(false);
        if (moves.Count == 0)
        {
            return await WithoutMapAsync(documentId, tableIds, months, today, lineage, ct).ConfigureAwait(false);
        }

        // The project may have moved on since: the month column of the map is one of an older version then.
        var stands = months.Keys
            .SelectMany(id => lineage[id].Linked.Union(lineage[id].Doubtful).Append(id).Distinct()
                .Select(other => (Id: other, Today: id, Doubt: other != id && lineage[id].Doubtful.Contains(other))))
            .ToLookup(c => c.Id);
        var pairs = moves.Where(m => m.ColumnDefId != 0 && stands.Contains(m.MonthColumnId)).ToList();
        if (pairs.Count == 0)
        {
            return [];
        }

        // An entry may be older than the version the project left: the same column, on the versions before it.
        var before = (await _paths.LineageInDoubtAsync(pairs.Select(p => p.ColumnDefId).Distinct().ToList(), documentId, ct).ConfigureAwait(false)).ByColumn;
        return
        [
            .. pairs
                .SelectMany(p => stands[p.MonthColumnId].SelectMany(s => before[p.ColumnDefId].Linked.Union(before[p.ColumnDefId].Doubtful)
                    .Select(id => new EntryOfMonth(id, p.Month, s.Today, s.Doubt || before[p.ColumnDefId].Doubtful.Contains(id)))))
                .Where(e => !today.ContainsKey(e.Id))
                .GroupBy(e => (e.Id, e.Month, e.Column))
                .Select(g => g.First() with { Doubt = g.All(e => e.Doubt) }),
        ];
    }

    /// <summary>
    /// No event says where the months went. A former column belongs to the month columns with the usual code of its own, or, when none has it, to
    /// all of that month; nothing of it is certain. Only where today's version is one the months were put into: with a copy for each month there was no such
    /// move to look for, and a former column without a counterpart has simply been dropped.
    /// </summary>
    private async Task<IReadOnlyList<EntryOfMonth>> WithoutMapAsync(
        long documentId, IReadOnlyCollection<int> tableIds, Dictionary<int, ColumnOfToday> months, IReadOnlyDictionary<int, ColumnOfToday> today,
        IReadOnlyDictionary<int, Lineage> lineage, CancellationToken ct)
    {
        var asked = months.Keys.ToList();
        var ofYear = await (
                from c in db.ColumnDefs.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where asked.Contains(c.Id) && v.Layout == TemplateLayout.YearWithMonthColumns
                select c.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (ofYear.Count == 0)
        {
            return [];
        }

        months = ofYear.ToDictionary(id => id, id => months[id]);
        var tables = (await _paths.TableLineageAsync(tableIds, documentId, ct).ConfigureAwait(false)).Values.SelectMany(ids => ids).Distinct().ToList();
        var former = await (
                from c in db.ColumnDefs.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where tables.Contains(t.Id) && v.Layout == TemplateLayout.PerMonthCopies && !c.IsMonthColumn
                select new { c.Id, c.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var known = lineage.Values.SelectMany(l => l.Linked).ToHashSet();
        return
        [
            .. former.Where(c => !known.Contains(c.Id) && !today.ContainsKey(c.Id)).SelectMany(c =>
            {
                var usual = months.Where(m => string.Equals(
                    MonthColumnCodes.Default.CodeOf(c.Code, m.Value.Month!.Value), m.Value.Code, StringComparison.OrdinalIgnoreCase)).ToList();
                return (usual.Count > 0 ? usual : [.. months]).Select(m => new EntryOfMonth(c.Id, m.Value.Month!.Value, m.Key, Doubt: true));
            }),
        ];
    }

    /// <inheritdoc cref="ProjectVersionPaths.ReadAgain"/>
    public void ReadMovesAgain() => _versionPaths.ReadAgain();

    /// <inheritdoc cref="ProjectVersionPaths.LastMoveAsync"/>
    public Task<long?> LastMoveAsync(int projectId, IEnumerable<int> batch, CancellationToken ct) => _versionPaths.LastMoveAsync(projectId, batch, ct);

    /// <inheritdoc cref="ProjectVersionPaths.MayReturnAsync"/>
    public Task<bool> MayReturnAsync(int projectId, IEnumerable<int> batch, CancellationToken ct) => _versionPaths.MayReturnAsync(projectId, batch, ct);

    /// <summary>
    /// The moves of a project: what is remembered and the events since. A move of another template of the project, or one made by another
    /// server, comes after the answer was remembered, so an answer is never taken without a look at them.
    /// </summary>
    private async Task<IReadOnlyList<MonthMove>> MovesAsync(int projectId, CancellationToken ct)
    {
        var kept = memory is null ? _read.GetValueOrDefault(projectId) : memory.Find(projectId);
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        var found = await db.Database
            .SqlQueryRaw<MonthMove>(
                MonthMovesSql,
                new SqlParameter("@projectId", SqlDbType.Int) { Value = projectId },
                new SqlParameter("@after", SqlDbType.DateTime2) { Value = kept is null ? DBNull.Value : kept.ReadAt - Overlap })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var added = kept is null ? found : [.. found.Except(kept.Moves)];
        if (kept is not null && added.Count == 0)
        {
            return kept.Moves;
        }

        var read = new MonthMovesRead(now, kept is null ? found : [.. kept.Moves, .. added]);
        _read[projectId] = read;
        memory?.Keep(projectId, read);
        return read.Moves;
    }

    /// <summary>A former column whose entries of a month belong to a column of today.</summary>
    /// <param name="Id">The former column.</param>
    /// <param name="Month">Month of the entry.</param>
    /// <param name="Column">The month column of today.</param>
    /// <param name="Doubt">It is not certain.</param>
    internal sealed record EntryOfMonth(int Id, int Month, int Column, bool Doubt);
}
