// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.YearCells.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// pi-binding-year: bound cells of a table kept once a year whose column has no month. The table keeps such a cell, its mark and its value
/// of PI in the first month of the year.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A row with a month: the points and the state are those of that month. The cell is written from the document's table of the month,
/// so a closed first month does not matter, and an approved month holds back its own rows only.</item>
/// <item>No month at all: one number for the year. The newest month that has started and has data decides, as for a field mapping
/// (<c>MaterializeCollectedDataJob.SharedValues.cs</c>); every job works it out from the stored points, so the order of the jobs does not
/// matter. Written from the first month while that is open - no month but it takes part and a document costs nothing more - and from
/// the month of the job otherwise, where the writer asks the rule of the template as it does for a field mapping.</item>
/// </list>
/// Commands do not grow with documents: the months of the rows (one), the calendar of a year (one per year), the months with data (one), and
/// the reads of the points of <see cref="FoldBindingWindowsAsync"/>.
/// </remarks>
public sealed partial class MaterializeCollectedDataJob
{
    private static bool IsOfWholeYear(BindingWindow window) => window.Cell is { OfYearTable: true, Month: null };

    /// <summary>Row key - month, for the rows of a table with its months in rows; empty when it has none.</summary>
    private async Task<Dictionary<string, int?>> MonthsOfRowsAsync(int tableDefId, CancellationToken ct)
    {
        var rows = await db.RowDefs
            .AsNoTracking()
            .Where(r => r.TableDefId == tableDefId && !r.IsDeleted
                        && db.TableDefs.Any(t => t.Id == tableDefId && t.LayoutKind == TableLayoutKind.PerPeriodInstance))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return RowMonths.Resolve(rows).ToDictionary(m => m.Key.RowKey, m => (int?)m.Value, StringComparer.Ordinal);
    }

    /// <summary>Year - its first month in the calendar of the project; empty when no cell is kept there.</summary>
    private async Task<Dictionary<int, int>> FirstMonthsAsync(
        int projectId, List<BoundCell> cells, List<BindingPeriod> periods, CancellationToken ct)
    {
        var first = new Dictionary<int, int>();
        if (monthRouter is null || !cells.Exists(c => c.OfYearTable))
        {
            return first;
        }

        foreach (var year in periods.Select(p => p.Key / 100).Distinct())
        {
            if (await monthRouter.AnchorOfAsync(projectId, year, ct).ConfigureAwait(false) is { } month)
            {
                first[year] = month.Value;
            }
        }

        return first;
    }

    /// <summary>The table of the document in the first month of the year of the job; <c>null</c> - there is none.</summary>
    private async Task<(long Id, int PeriodKey)?> FirstMonthInstanceAsync(MaterializeTask task, int tableDefId, CancellationToken ct)
    {
        if (monthRouter is null
            || await monthRouter.AnchorOfAsync(task.ProjectId, task.PeriodKey / 100, ct).ConfigureAwait(false) is not { } month)
        {
            return null;
        }

        var key = month.Value;
        var id = await db.TableInstances
            .AsNoTracking()
            .OriginalOnly()
            .Where(i => i.DocumentId == task.DocumentId && i.TableDefId == tableDefId && i.PeriodKeyValue == key)
            .Select(i => (long?)i.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return id is { } found ? (found, key) : null;
    }

    /// <summary>The windows of every started month of the year for a cell of the whole year.</summary>
    private static IEnumerable<BindingWindow> WindowsOfYear(
        BoundCell cell, CellWindowSpec spec, int periodKey, List<BindingPeriod> periods, Dictionary<int, int> firstMonths, TimeZoneInfo zone)
    {
        var kept = firstMonths.GetValueOrDefault(periodKey / 100);
        if (periods.Find(p => p.Key == kept) is not { } first || periods.Find(p => p.Key == periodKey) is not { } own)
        {
            yield break;
        }

        // A month that is open for one document only must not take the write away from the others.
        var through = first.OpenForAll ? first : own.OpenForAll ? own : first.Writable ? first : own;
        foreach (var period in periods.Where(p => p.Key / 100 == periodKey / 100 && p.State != PeriodState.Scheduled))
        {
            var oneMonth = period.Start.Year == period.End.Year && period.Start.Month == period.End.Month;
            if (CellWindowRule.Resolve(period.Start, period.End, oneMonth ? period.Start.Month : null, spec, zone) is { } range)
            {
                yield return new BindingWindow(cell, period, range, through, kept);
            }
        }
    }

    /// <summary>
    /// One answer per cell of the whole year: that of the newest month with data. A month whose points cannot be worked out (mixed units, too
    /// many points) leaves the cell as it is: the number of an older month would look like the present one.
    /// </summary>
    private async Task<List<BindingFold>> FoldYearCellsAsync(
        MaterializeTask task, List<BindingWindow> windows, List<string> unitFailures, List<CoverageEvent> events, CancellationToken ct)
    {
        if (windows.Count == 0)
        {
            return [];
        }

        var withData = await WindowsWithDataAsync(task.SourceEntityId, windows, ct).ConfigureAwait(false);

        // The months that may answer, the newest first. A fold over time also takes the points at the edges of a month, so for it every month
        // may; the same when no month has data: only the look at all of them tells whether the source has taken points back.
        var byCell = windows
            .GroupBy(w => w.Cell.Binding.Id)
            .Select(g => (All: g.OrderByDescending(w => w.Period.Key).ToList(), Known: g.Where(withData.Contains).MaxBy(w => w.Period.Key)))
            .ToList();

        // Twice at most, whatever the number of months: the newest month, then all the older ones at once for the cells it had nothing for.
        var newest = await FoldBindingWindowsAsync(task, byCell.ConvertAll(c => c.Known ?? c.All[0]), unitFailures, events, ct).ConfigureAwait(false);
        var first = newest.ToDictionary(f => f.Window);
        var left = byCell.FindAll(c => c.Known is null && first.TryGetValue(c.All[0], out var fold) && fold.Value is null);
        var older = left.SelectMany(c => c.All.Skip(1)).ToList();
        if (older.Count == 0)
        {
            return newest;
        }

        var (failures, seen) = (new List<string>(), new List<CoverageEvent>());
        var folds = (await FoldBindingWindowsAsync(task, older, failures, seen, ct).ConfigureAwait(false)).ToDictionary(f => f.Window);
        var answers = newest.FindAll(f => !left.Exists(c => ReferenceEquals(c.All[0], f.Window)));
        var decided = new HashSet<int>();
        foreach (var cell in left)
        {
            var answer = first[cell.All[0]];
            foreach (var window in cell.All.Skip(1))
            {
                if (!folds.TryGetValue(window, out var fold))
                {
                    decided.Add(window.Period.Key);
                    unitFailures.AddRange(failures.Where(f => f.StartsWith(LabelOf(window.Cell), StringComparison.Ordinal)));
                    answer = null;
                    break;
                }

                if (fold.Value is not null)
                {
                    decided.Add(window.Period.Key);
                    answer = fold;
                    break;
                }

                answer = fold.Write && !answer.Write ? fold : answer;
            }

            if (answer is not null)
            {
                answers.Add(answer);
            }
        }

        events.AddRange(seen.Where(e => e.Status != CollectionCoverage.SkippedNoData && decided.Contains(e.PeriodKey.Value)));
        return answers;
    }

    /// <summary>The windows with at least one usable point - one command.</summary>
    private async Task<HashSet<BindingWindow>> WindowsWithDataAsync(int sourceEntityId, List<BindingWindow> windows, CancellationToken ct)
    {
        var asked = windows.FindAll(w => !CollectedFold.IsTimeFold(w.Cell.Binding.Aggregation));
        var ranges = asked.Select(w => w.Range).Distinct().ToList();
        var numberOf = ranges.Select((range, i) => (range, i)).ToDictionary(r => r.range, r => r.i);
        var found = await MonthsWithDataAsync(
                sourceEntityId,
                [.. asked.Select(w => w.Cell.Field).Distinct()],
                numberOf.ToDictionary(n => n.Value, n => (Domain.Entities.Documents.Period.UtcRange?)n.Key),
                ct)
            .ConfigureAwait(false);
        return [.. asked.Where(w => found.Contains((w.Cell.Field.ToUpperInvariant(), numberOf[w.Range])))];
    }
}
