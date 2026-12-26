// src/Ecr.Infrastructure/Persistence/SourceNotesRecount.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Counts the issues about a source document anew for the months of a list whose check is older than the source or the results, by the
/// rules of the Issues panel (<see cref="DocumentSourceMonthGate"/>): so the list shows a number and not «N+».
/// </summary>
/// <remarks>
/// <para>
/// The number of commands does not depend on the number of documents, only on the number of source documents they read. Nothing is kept
/// between two answers: the number is always the one of this moment, whoever asks.
/// </para>
/// <para>
/// ⛔ No reader here, as in <see cref="DocumentIssueCounts"/>: the number covers the whole document, and a reader who does not see all of
/// it gets none.
/// </para>
/// <para>
/// Not counted anew: more than <see cref="MaxDocuments"/> documents of one answer, and a month with older numbers while any recalculation
/// waits or runs (it may be the one that will renew them; asking that for each month costs commands for each). They keep «N+».
/// </para>
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="graph">Dependency graph of templates.</param>
/// <param name="emptyMonths">Months of the source without data.</param>
/// <param name="periods">Periods and the project window; <c>null</c> (tests) - no month is closed for good.</param>
public sealed class SourceNotesRecount(
    EcrDbContext db, IDependencyGraphProvider graph, SourceEmptyMonths emptyMonths, IPeriodStore? periods = null)
{
    /// <summary>Documents counted anew in one answer: a page of the screen. The rest of a larger one keeps «N+».</summary>
    internal const int MaxDocuments = 50;

    /// <summary>Counts with the services of the application.</summary>
    /// <param name="sp">Service provider.</param>
    public static SourceNotesRecount Create(IServiceProvider sp)
    {
        ArgumentNullException.ThrowIfNull(sp);
        return new SourceNotesRecount(
            sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IDependencyGraphProvider>(), SourceEmptyMonths.Create(sp),
            sp.GetService<IPeriodStore>());
    }

    /// <summary>A month of a document.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="ProjectId">Its project.</param>
    /// <param name="PeriodKey">Month.</param>
    internal readonly record struct Month(long DocumentId, int ProjectId, int PeriodKey);

    /// <summary>What a check of the month would count about the source now.</summary>
    /// <param name="Outdated">1 - the month was calculated from source data that has changed since, and a recalculation may still renew it.</param>
    /// <param name="Noted">Months of the source without data or with an ambiguous condition, and closed months with older numbers.</param>
    internal readonly record struct Counted(int Outdated, int Noted);

    /// <summary>Counts the months; a month that is not in the answer was not counted.</summary>
    /// <param name="months">Months of documents that read a source.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<Dictionary<(long DocumentId, int PeriodKey), Counted>> OfMonthsAsync(IReadOnlyCollection<Month> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);
        var asked = months.GroupBy(m => m.DocumentId).OrderBy(d => d.Key).Take(MaxDocuments).ToList();
        if (asked.Count == 0)
        {
            return [];
        }

        var byDocument = asked.ToDictionary(d => d.Key, d => (IReadOnlyList<int>)[.. d.Select(m => m.PeriodKey).Distinct().Order()]);
        var projects = asked.ToDictionary(d => d.Key, d => d.First().ProjectId);

        var empty = await emptyMonths.ListOfDocumentsAsync(byDocument, ct).ConfigureAwait(false);
        var older = (await new DocumentSourceIssues(db, graph).ListDraftsAsync(byDocument, ct).ConfigureAwait(false))
            .SelectMany(d => d.Value.Select(r => (DocumentId: d.Key, Row: r)))
            .ToLookup(r => (r.DocumentId, r.Row.PeriodKey), r => r.Row);
        var closed = await ClosedForGoodAsync([.. older.Select(m => m.Key)], projects, ct).ConfigureAwait(false);
        var awaited = older.Count > 0
                      && await db.JobProgresses.AsNoTracking().AnyAsync(j => j.State == "Queued" || j.State == "Running", ct).ConfigureAwait(false);

        var result = new Dictionary<(long DocumentId, int PeriodKey), Counted>();
        foreach (var month in byDocument.SelectMany(d => d.Value.Select(p => (DocumentId: d.Key, PeriodKey: p))))
        {
            var rows = older[month].ToList();
            if (rows.Count > 0 && awaited)
            {
                continue;
            }

            // The panel: one item for a kind and a source document, its number is the number of months.
            var noted = (empty.GetValueOrDefault(month.DocumentId) ?? [])
                .Where(r => r.PeriodKey == month.PeriodKey)
                .Select(r => (r.Kind, r.SourceDocumentId, r.MonthNumber))
                .Distinct()
                .Count();
            result[month] = closed.Contains(month)
                ? new Counted(0, noted + rows.Select(r => (r.SourceDocumentId, r.MonthNumber)).Distinct().Count())
                : new Counted(rows.Count > 0 ? 1 : 0, noted);
        }

        return result;
    }

    /// <summary>Which of the months no recalculation may write any more (<see cref="ClosedMonths"/>), a command per project and per month.</summary>
    private async Task<HashSet<(long DocumentId, int PeriodKey)>> ClosedForGoodAsync(
        List<(long DocumentId, int PeriodKey)> months, Dictionary<long, int> projects, CancellationToken ct)
    {
        var closed = new HashSet<(long DocumentId, int PeriodKey)>();
        if (periods is null || months.Count == 0)
        {
            return closed;
        }

        var ended = new HashSet<int>();
        foreach (var project in months.Select(m => projects[m.DocumentId]).Distinct().ToList())
        {
            var window = await periods.FindProjectRecalculationWindowAsync(project, ct).ConfigureAwait(false);
            if (RecalculationWritePolicy.Check(window, PeriodState.Closed, hasSubmittedSheets: false) != RecalculationWriteDenial.None)
            {
                ended.Add(project);
            }
        }

        foreach (var month in months.Where(m => ended.Contains(projects[m.DocumentId])).GroupBy(m => m.PeriodKey).ToList())
        {
            var states = await periods.FindPeriodStatesOfDocumentsAsync([.. month.Select(m => m.DocumentId)], month.Key, ct).ConfigureAwait(false);
            closed.UnionWith(states.Where(s => s.Value == PeriodState.Closed).Select(s => (s.Key, month.Key)));
        }

        return closed;
    }
}
