// src/Ecr.Infrastructure/Persistence/EntriesUnderCodesOfToday.cs
using System.Data;
using System.Text.Json;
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
    /// <returns>JSON: <c>c</c> column of the entry, <c>n</c> code of today (none - the column is no more), <c>d</c> not certain, <c>m</c> only in this month.</returns>
    public async Task<string> OfTablesAsync(
        int projectId, long documentId, IReadOnlyCollection<int> tableIds, IReadOnlyDictionary<int, ColumnOfToday> today, CancellationToken ct)
    {
        var lineage = await _paths.LineageInDoubtAsync(today.Keys.ToList(), documentId, ct).ConfigureAwait(false);
        var byMonth = await OfMonthsAsync(projectId, documentId, tableIds, today, lineage.ByColumn, ct).ConfigureAwait(false);
        var monthly = byMonth.Select(e => e.Id).ToHashSet();
        var others = lineage.ByColumn
            .SelectMany(p => p.Value.Linked.Union(p.Value.Doubtful)
                .Select(id => (Id: id, today[p.Key].Code, Doubt: monthly.Contains(id) || p.Value.Doubtful.Contains(id))))
            .Where(c => (monthly.Contains(c.Id) || lineage.Codes.ContainsKey(c.Id)) && !today.ContainsKey(c.Id))
            .GroupBy(c => c.Id)
            .Where(g => g.Count() > 1 || g.Any(c => c.Doubt || !string.Equals(lineage.Codes[c.Id], c.Code, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(g => g)
            .Select(c => new { c = c.Id, n = (string?)c.Code, d = c.Doubt, m = (int?)null })
            .Concat(lineage.Others.Where(id => !today.ContainsKey(id) && !monthly.Contains(id))
                .Select(id => new { c = id, n = (string?)null, d = false, m = (int?)null }))
            .Concat(byMonth.Select(e => new { c = e.Id, n = (string?)today[e.Column].Code, d = e.Doubt, m = (int?)e.Month }))
            .ToList();
        return others.Count == 0 ? None : JsonSerializer.Serialize(others);
    }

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
