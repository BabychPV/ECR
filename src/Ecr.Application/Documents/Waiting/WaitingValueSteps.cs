// src/Ecr.Application/Documents/Waiting/WaitingValueSteps.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Documents.Waiting;

/// <summary>One short transaction that saves waiting cells: which cells, and every sheet and month to lock and read again.</summary>
/// <param name="Locks">In the one order of all writers: sheet, copy, period.</param>
/// <param name="Cells">Cells of this transaction.</param>
public sealed record WaitingHoldStep(IReadOnlyList<DependentReaderLocks.Step> Locks, IReadOnlyList<WaitingCellOutcome> Cells)
{
    /// <summary>Cells of one transaction: the locks are held only as long as one statement needs.</summary>
    public const int CellsPerStep = 1_000;

    /// <summary>Splits the cells that were not written into transactions.</summary>
    /// <param name="sheetDefId">Sheet of the cells.</param>
    /// <param name="copyId">Its copy; <c>null</c> — the original.</param>
    /// <param name="write">Outcomes of the run.</param>
    /// <remarks>
    /// The locks are those of the sheet of the cells AND of everything that blocks them: what blocks is often another sheet or month, and
    /// its return at this very moment must either wait for us or be seen by us.
    /// </remarks>
    public static IReadOnlyList<WaitingHoldStep> Of(int sheetDefId, long? copyId, WaitingValueWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var own = new DependentReaderLocks.Step(sheetDefId, copyId, write.PeriodKey, Reader: false);
        return
        [
            .. write.Outcomes
                .Where(o => o.Result == WaitingCellResult.Held || (o.Result == WaitingCellResult.NotWritten && write.HasStored))
                .Chunk(CellsPerStep)
                .Select(cells => new WaitingHoldStep(
                    [
                        .. cells
                            .SelectMany(c => c.Blockers ?? [])
                            .SelectMany(b => b.Periods.Select(p => new DependentReaderLocks.Step(b.SheetDefId, b.CopyId, p, Reader: true)))
                            .Where(s => (s.SheetDefId, s.CopyId, s.Period) != (own.SheetDefId, own.CopyId, own.Period))
                            .Append(own)
                            .Distinct()
                            .OrderBy(s => s.SheetDefId).ThenBy(s => s.CopyId ?? 0).ThenBy(s => s.Period),
                    ],
                    cells)),
        ];
    }

    /// <summary>
    /// Whether each held cell is still blocked by the states read under the locks. If one is not, nothing is saved and the write is planned
    /// again: skipping the cell could lose the number, the job of the return may have run already with an older one.
    /// </summary>
    /// <param name="statusOf">State of a sheet in a month, read under the locks.</param>
    public bool StillHolds(Func<int, long?, int, Domain.Enums.DocumentStatus?> statusOf)
        => Cells.Where(c => c.Result == WaitingCellResult.Held).All(c => WaitingBlockers.StillBlocking(c.Blockers ?? [], statusOf).Count > 0);
}

/// <summary>What the nightly check does with a waiting value.</summary>
public enum WaitingSweepAction
{
    /// <summary>It waits as it should.</summary>
    Keep,

    /// <summary>Nothing blocks it, or no run has seen it for long: the ordinary job of its origin is queued; the job decides.</summary>
    Queue,

    /// <summary>Its cell or its mapping is gone: there is nothing to write and nowhere to.</summary>
    Delete,
}

/// <summary>The rule of the nightly check.</summary>
public static class WaitingSweep
{
    /// <summary>No run has looked at the value for so long: its job was lost, or its source is no longer collected.</summary>
    public static readonly TimeSpan UnseenFor = TimeSpan.FromDays(1) + WaitingCellValue.SeenEvery;

    /// <summary>Decides.</summary>
    /// <param name="value">Stored value.</param>
    /// <param name="exists">Its instance, row and column exist and its mapping is active.</param>
    /// <param name="stillBlocking">What still blocks it (<see cref="WaitingBlockers.StillBlocking"/>); a sheet that is no longer in the document does not.</param>
    /// <param name="utcNow">Now.</param>
    public static WaitingSweepAction Of(
        WaitingCellValue value, bool exists, IReadOnlyCollection<WaitingBlocker> stillBlocking, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Of(value.LastSeenAt, exists, stillBlocking, utcNow);
    }

    /// <summary>The same for values that share their blockers.</summary>
    /// <param name="lastSeenAt">The oldest <see cref="WaitingCellValue.LastSeenAt"/> of them.</param>
    /// <param name="exists">As above.</param>
    /// <param name="stillBlocking">As above.</param>
    /// <param name="utcNow">Now.</param>
    public static WaitingSweepAction Of(
        DateTime lastSeenAt, bool exists, IReadOnlyCollection<WaitingBlocker> stillBlocking, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(stillBlocking);
        return !exists ? WaitingSweepAction.Delete
            : stillBlocking.Count == 0 || utcNow - lastSeenAt > UnseenFor ? WaitingSweepAction.Queue
            : WaitingSweepAction.Keep;
    }
}

/// <summary>Waiting values as issues of a document, for one reader.</summary>
/// <param name="BlockingSheetDefId">Sheet to return; <c>null</c> — a sheet or month the reader may not see, or nothing blocks any more.</param>
/// <param name="BlockingCopyId">Its copy.</param>
/// <param name="BlockingPeriod">Month to return; <c>null</c> — as above.</param>
/// <param name="State">What is happening to the values.</param>
/// <param name="Values">The values of cells the reader may see, by period, table, row and column.</param>
public sealed record WaitingValueIssue(
    int? BlockingSheetDefId, long? BlockingCopyId, int? BlockingPeriod, WaitingValueState State, IReadOnlyList<WaitingCellValue> Values)
{
    /// <summary>Groups the values by what the person has to return.</summary>
    /// <param name="values">Stored values of the document.</param>
    /// <param name="statusOf">Present state of a sheet in a month.</param>
    /// <param name="returnedAt">When the last month of the value was returned; <c>null</c> — not known.</param>
    /// <param name="canSeeCell">
    /// Whether the reader sees the table and column in a month. A value without a month belongs to every month of the year, so the reader
    /// sees it if he sees them in ANY of them, not only in January where the cell is stored; a value of a month — in that month.
    /// </param>
    /// <param name="canSeeSheet">Whether the reader sees a sheet in a month.</param>
    /// <param name="isMonthColumn">Whether a column belongs to a month.</param>
    /// <param name="utcNow">Now.</param>
    /// <remarks>
    /// A value blocked by two months is in both groups: both have to be returned. A blocker the reader may not see gives a group without a
    /// name (another sheet), never a missing one: the value waits all the same.
    /// </remarks>
    public static IReadOnlyList<WaitingValueIssue> Of(
        IEnumerable<WaitingCellValue> values,
        Func<int, long?, int, Domain.Enums.DocumentStatus?> statusOf,
        Func<WaitingCellValue, DateTime?> returnedAt,
        Func<int, int, int, bool> canSeeCell,
        Func<int, int, bool> canSeeSheet,
        Func<int, bool> isMonthColumn,
        DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(returnedAt);
        ArgumentNullException.ThrowIfNull(canSeeCell);
        ArgumentNullException.ThrowIfNull(canSeeSheet);
        ArgumentNullException.ThrowIfNull(isMonthColumn);

        var groups = new Dictionary<(int? Sheet, long? Copy, int? Period, WaitingValueState State), List<WaitingCellValue>>();
        foreach (var value in values)
        {
            var year = value.PeriodKey / 100 * 100;
            IEnumerable<int> months = isMonthColumn(value.ColumnDefId) ? [value.PeriodKey] : Enumerable.Range(year + 1, 12);
            if (!months.Any(m => canSeeCell(value.TableDefId, value.ColumnDefId, m)))
            {
                continue;
            }

            var still = WaitingBlockers.StillBlocking(WaitingBlockers.Parse(value.BlockersJson), statusOf);
            var state = WaitingBlockers.StateOf(still, value.LastSeenAt, returnedAt(value), utcNow);
            var keys = still.Count == 0
                ? [(null, null, null, state)]
                : still
                    .SelectMany(b => b.Periods.Select(p => canSeeSheet(b.SheetDefId, p)
                        ? ((int?)b.SheetDefId, b.CopyId, (int?)p, state)
                        : (null, (long?)null, null, state)))
                    .Distinct();
            foreach (var key in keys)
            {
                if (!groups.TryGetValue(key, out var list))
                {
                    groups[key] = list = [];
                }

                list.Add(value);
            }
        }

        return
        [
            .. groups
                .OrderBy(g => g.Key.State).ThenBy(g => g.Key.Period ?? int.MaxValue).ThenBy(g => g.Key.Sheet ?? int.MaxValue).ThenBy(g => g.Key.Copy ?? 0)
                .Select(g => new WaitingValueIssue(
                    g.Key.Sheet, g.Key.Copy, g.Key.Period, g.Key.State,
                    [
                        .. g.Value.OrderBy(v => v.PeriodKey).ThenBy(v => v.TableDefId).ThenBy(v => v.TableInstanceId)
                            .ThenBy(v => v.RowKey, StringComparer.Ordinal).ThenBy(v => v.ColumnDefId),
                    ])),
        ];
    }
}
