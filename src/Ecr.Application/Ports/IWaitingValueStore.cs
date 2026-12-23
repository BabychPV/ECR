// src/Ecr.Application/Ports/IWaitingValueStore.cs
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>Automatic values that wait because an approved month shows their cells (<see cref="WaitingCellValue"/>).</summary>
/// <remarks>
/// Two callers in one run, and in this order: first <see cref="HoldAsync"/> in short transactions of its own, then
/// <see cref="ReleaseAsync"/> in the transaction that writes the cells. A cell that waits is never one that is written.
/// </remarks>
public interface IWaitingValueStore
{
    /// <summary>
    /// Saves the cells that were not written (<see cref="WaitingCellResult.Held"/>, <see cref="WaitingCellResult.NotWritten"/>). The
    /// caller holds the locks of the sheet of the cells and of every blocker and has read their states again under them.
    /// </summary>
    /// <param name="write">Outcomes of one instance and origin.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task HoldAsync(WaitingValueWrite write, CancellationToken ct);

    /// <summary>
    /// Removes the cells that no longer wait (<see cref="WaitingCellResult.Settled"/>), in the transaction that writes them. No
    /// command when the instance had none.
    /// </summary>
    /// <param name="write">Outcomes of one instance and origin.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ReleaseAsync(WaitingValueWrite write, CancellationToken ct);

    /// <summary>What waits in the document in the given periods, by period, table, row and column; the reader's rights are the caller's.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods of the instances.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<WaitingCellValue>> ListAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
}

/// <summary>What one run found in one instance: an outcome for every bound cell it looked at, also for those without data.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="TableInstanceId">Instance that owns the cells.</param>
/// <param name="PeriodKey">Its period.</param>
/// <param name="Origin">What brings the values.</param>
/// <param name="Outcomes">One per cell. A cell that is not here was not looked at (the source did not answer): it stays as it was.</param>
/// <param name="HasStored">Whether the instance had waiting values when it was read.</param>
public sealed record WaitingValueWrite(
    long DocumentId,
    int TableDefId,
    long TableInstanceId,
    int PeriodKey,
    WaitingValueOrigin Origin,
    IReadOnlyList<WaitingCellOutcome> Outcomes,
    bool HasStored = true)
{
    /// <summary>Nothing to save and nothing to clear: no command.</summary>
    public bool IsIdle => !HasStored && !Outcomes.Any(o => o.Result == WaitingCellResult.Held);
}

/// <summary>How a run ended for one cell.</summary>
public enum WaitingCellResult
{
    /// <summary>Nothing waits: written, the same value is there already, a person's value holds the cell, or the source has none any more.</summary>
    Settled = 1,

    /// <summary>An approved month shows the cell: the value waits.</summary>
    Held = 2,

    /// <summary>Not written for another reason: a value that waits goes on waiting; a new one does not begin.</summary>
    NotWritten = 3,
}

/// <summary>Cell of an instance.</summary>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnDefId">Column.</param>
public readonly record struct WaitingCellAddress(string RowKey, int ColumnDefId);

/// <summary>Outcome of a run for one cell.</summary>
/// <param name="Cell">Cell.</param>
/// <param name="Result">How it ended.</param>
/// <param name="Reason">Why it was not written; <c>null</c> — settled.</param>
/// <param name="Value">Value as text; <c>null</c> — the source clears the cell.</param>
/// <param name="Blockers">What a held value waits for; at least one.</param>
/// <param name="SourceEntityId">Source; <c>null</c> — a permit.</param>
/// <param name="MapId">Mapping or binding.</param>
public sealed record WaitingCellOutcome(
    WaitingCellAddress Cell,
    WaitingCellResult Result,
    WaitingValueReason? Reason = null,
    string? Value = null,
    IReadOnlyList<WaitingBlocker>? Blockers = null,
    int? SourceEntityId = null,
    int? MapId = null);

/// <summary>A sheet whose approved months show the cell.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="CopyId">Copy of the sheet; <c>null</c> — the original.</param>
/// <param name="Periods">Its months.</param>
/// <param name="Shared">
/// The cell is a value without a month shown by these months (<c>DependentMonthsRule</c>); <c>false</c> — it belongs to the month
/// itself (<c>SourceMonthRule</c>).
/// </param>
public sealed record WaitingBlocker(int SheetDefId, long? CopyId, IReadOnlyList<int> Periods, bool Shared);
