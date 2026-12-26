using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: a calculation that ran while a change of a binding or of a row filter, or a new version of a
/// methodology, was being saved may have read the old settings and still look newer than the change. Its months are marked again, later than the run.
/// </summary>
/// <remarks>
/// ⚠ Limits. The second mark is written after the commit of the change: it is lost if the process stops in between. The run may also have
/// read the new settings: then the month is calculated once more. The calculations that a change sees going on are marked before it commits
/// (<see cref="ListReachedAsync"/>), so only one that began after that can lose its mark.
/// </remarks>
internal static class OverlappingRunMark
{
    /// <summary>
    /// Months of the tables that are calculated, or were being calculated since the change (a first calculation too: it may have read the settings from before).
    /// </summary>
    /// <param name="months">Runs and months of the tables.</param>
    /// <param name="tables">Tables whose numbers the change can alter.</param>
    /// <param name="since">Moment of the change.</param>
    /// <param name="until">Now.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per document and month, ordered by document and month.</returns>
    public static async Task<IEnumerable<CalculatedTableMonth>> ListReachedAsync(
        IBindingMonthStore months, IReadOnlyCollection<int> tables, DateTime since, DateTime until, CancellationToken ct)
    {
        // First the calculations that go on: one that ends between the two questions is among the calculated months then.
        var going = await months.ListCalculatedDuringAsync(tables, since, until, ct).ConfigureAwait(false);
        return (await months.ListCalculatedAsync(tables, ct).ConfigureAwait(false))
            .Concat(going)
            .DistinctBy(m => (m.DocumentId, m.PeriodKey))
            .OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey);
    }

    /// <summary>Looks for such a calculation after the commit and marks its months again.</summary>
    /// <param name="months">Runs and months of the tables.</param>
    /// <param name="tables">Tables whose numbers the change can alter.</param>
    /// <param name="changedAt">Moment of the change, taken before its months were listed.</param>
    /// <param name="marked">Months marked with the change; empty - no entry was written, whatever was listed.</param>
    /// <param name="relistAsync">The months the change reaches now.</param>
    /// <param name="published">The change is a publication: the mark names it.</param>
    /// <returns>The months listed again when they were marked; <c>null</c> - there was no such calculation.</returns>
    public static async Task<IReadOnlyList<CalculatedTableMonth>?> WriteAsync(
        IBindingMonthStore months, IReadOnlyCollection<int> tables, DateTime changedAt, IReadOnlyList<CalculatedTableMonth> marked,
        Func<CancellationToken, Task<IReadOnlyList<CalculatedTableMonth>>> relistAsync, bool published = false)
    {
        // Without a mark any run counts that has not finished: it may have read the settings before the commit.
        var overlaps = tables.Count > 0
                       && await months.RunOverlapsAsync(tables, changedAt, alsoRunning: marked.Count == 0, CancellationToken.None).ConfigureAwait(false);
        if (marked.Count > 0 && !overlaps)
        {
            return null;
        }

        // Without a mark a run that began before the change may have finished since the months were listed.
        var reached = await relistAsync(CancellationToken.None).ConfigureAwait(false);
        if (reached.Count == 0)
        {
            return null;
        }

        await (published
                ? months.MarkPublishedAsync(tables, reached, CancellationToken.None)
                : months.MarkAsync(tables, reached, CancellationToken.None))
            .ConfigureAwait(false);
        return reached;
    }
}
