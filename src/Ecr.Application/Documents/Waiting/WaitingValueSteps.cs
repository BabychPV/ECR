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
