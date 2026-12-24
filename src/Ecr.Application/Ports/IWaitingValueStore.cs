// src/Ecr.Application/Ports/IWaitingValueStore.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>Automatic values that wait because an approved month shows their cells (<see cref="WaitingCellValue"/>).</summary>
/// <remarks>Only the storage; who holds and who releases is <see cref="Documents.Waiting.WaitingValueRecorder"/>.</remarks>
public interface IWaitingValueStore
{
    /// <summary>What is stored for the cells of the writes, not tracked. One command.</summary>
    /// <param name="writes">Outcomes of a run.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<WaitingCellValue>> ReadAsync(IReadOnlyCollection<WaitingValueWrite> writes, CancellationToken ct);

    /// <summary>
    /// Approved states of the given sheets in the given months, the original of a sheet and its copies: which of them really blocks.
    /// </summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="sheetDefIds">Sheets.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ApprovedBlockerMonth>> ApprovedAsync(
        IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> sheetDefIds, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// Saves a plan of one instance, in the transaction and under the locks of the caller. A cell whose instance is gone or has moved to
    /// another table is not saved: the move queues a collection of its own.
    /// </summary>
    /// <param name="plan">Plan.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task SaveAsync(WaitingValuePlan plan, CancellationToken ct);

    /// <summary>Notes that the cells of the writes that are not settled still wait: their lines grow younger than every run that began before. One command.</summary>
    /// <param name="writes">Outcomes of a run.</param>
    /// <param name="utcNow">Time of the run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many lines there were.</returns>
    public Task<int> TouchAsync(IReadOnlyCollection<WaitingValueWrite> writes, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// The point in the history of the database from which lines are younger than the run that asks. To be taken BEFORE the run reads its
    /// source. Not a clock: it comes from the row versions, so the clocks of the nodes do not matter.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<long> MarkAsync(CancellationToken ct);

    /// <summary>The same, or <c>null</c> when the source has nothing waiting. One command.</summary>
    /// <param name="sourceEntityId">Source.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long?> MarkIfWaitingAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>
    /// Removes the settled cells of the writes. One command. A line that any run has found waiting after <paramref name="mark"/> stays:
    /// that run has read the source later than this one.
    /// </summary>
    /// <param name="writes">Outcomes of a run; only <see cref="WaitingCellResult.Settled"/> counts.</param>
    /// <param name="mark"><see cref="MarkAsync"/> of the run.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ReleaseAsync(IReadOnlyCollection<WaitingValueWrite> writes, long mark, CancellationToken ct);

    /// <summary>Records or takes back the decision of a person to leave the approved values. Values that are others by now are not touched.</summary>
    /// <param name="cells">The values as the person saw them, with what stands in their cells.</param>
    /// <param name="userId">Who decides.</param>
    /// <param name="leftAt">Time of the decision; <c>null</c> — it is taken back.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many lines were changed.</returns>
    public Task<int> LeaveAsync(IReadOnlyCollection<WaitingDecidedCell> cells, int userId, DateTime? leftAt, CancellationToken ct);

    /// <summary>
    /// Ends the decisions of a document to leave approved values that are others by now. Called with an approval, in its transaction: the
    /// list of documents counts what nobody has decided about and never compares values itself.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task EndDecisionsAsync(long documentId, CancellationToken ct);

    /// <summary>What waits in the document in the given periods, by period, table, row and column; the reader's rights are the caller's.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods of the instances.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<WaitingCellValue>> ListAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
}

/// <summary>An approved sheet of a document in a month.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="CopyId">Its copy; <c>null</c> — the original.</param>
/// <param name="PeriodKey">Month.</param>
public sealed record ApprovedBlockerMonth(long DocumentId, int SheetDefId, long? CopyId, int PeriodKey);

/// <summary>What brings a value, for the record of a value that waits.</summary>
/// <param name="Origin">Kind of the source.</param>
/// <param name="SourceEntityId">Source; <c>null</c> — a permit.</param>
/// <param name="MapId">Mapping of the source or binding of the permit.</param>
/// <param name="Mark">
/// <see cref="IWaitingValueStore.MarkAsync"/> taken before the source was read; <c>null</c> — nothing was waiting then: this run removes
/// no line, the next one does.
/// </param>
public sealed record WaitingValueSource(WaitingValueOrigin Origin, int? SourceEntityId, int? MapId, long? Mark = null);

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
    public bool IsIdle => !HasStored && !Outcomes.Any(o => o.Ending == WaitingCellResult.Held);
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
/// <param name="Ending">How it ended.</param>
/// <param name="Reason">Why it was not written; <c>null</c> — settled.</param>
/// <param name="Value">Value as text; <c>null</c> — the source clears the cell.</param>
/// <param name="Blockers">What a held value waits for; at least one.</param>
/// <param name="SourceEntityId">Source; <c>null</c> — a permit.</param>
/// <param name="MapId">Mapping or binding.</param>
public sealed record WaitingCellOutcome(
    WaitingCellAddress Cell,
    WaitingCellResult Ending,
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

/// <summary>A cell a person decides about.</summary>
/// <param name="Value">The value of the source that waits.</param>
/// <param name="Approved">What stands in the cell, as stored text; <c>null</c> — it is empty.</param>
public sealed record WaitingDecidedCell(WaitingCellValue Value, string? Approved);
