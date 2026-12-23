// src/Ecr.Application/Ports/IWaitingValueStore.cs
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>Automatic values that wait because an approved month shows their cells (<see cref="WaitingCellValue"/>).</summary>
/// <remarks>
/// Always called in the transaction that writes the cells, under the locks of the sheets: a month returned meanwhile must not leave a
/// value that waits for nothing.
/// </remarks>
public interface IWaitingValueStore
{
    /// <summary>
    /// Replaces what waits in the cells a run has checked: a cell that is not in <see cref="WaitingValueWrite.Waiting"/> no longer
    /// waits, whatever the reason (written, the same value again, kept by hand, no data any more). Cells that were not checked stay.
    /// One command for any number of cells; none when nothing waits and nothing waited.
    /// </summary>
    /// <param name="writes">One per instance and origin.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ReplaceAsync(IReadOnlyList<WaitingValueWrite> writes, CancellationToken ct);

    /// <summary>What waits in the document in the given periods, by period, table, row and column; the reader's rights are the caller's.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods of the instances.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<WaitingCellValue>> ListAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
}

/// <summary>What one run found in one instance.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="TableInstanceId">Instance that owns the cells.</param>
/// <param name="PeriodKey">Its period.</param>
/// <param name="Origin">What brings the values.</param>
/// <param name="Checked">All cells the run had a decision for.</param>
/// <param name="Waiting">Those of them that wait.</param>
/// <param name="HasStored">Whether the instance had waiting values when it was read; <c>false</c> with nothing waiting — no command.</param>
public sealed record WaitingValueWrite(
    long DocumentId,
    int TableDefId,
    long TableInstanceId,
    int PeriodKey,
    WaitingValueOrigin Origin,
    IReadOnlyCollection<WaitingCellAddress> Checked,
    IReadOnlyList<WaitingCell> Waiting,
    bool HasStored = true)
{
    /// <summary>There is nothing to save and nothing to clear.</summary>
    public bool IsIdle => Waiting.Count == 0 && (!HasStored || Checked.Count == 0);
}

/// <summary>Cell of an instance.</summary>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnDefId">Column.</param>
public readonly record struct WaitingCellAddress(string RowKey, int ColumnDefId);

/// <summary>A cell whose value waits.</summary>
/// <param name="Cell">Cell.</param>
/// <param name="Value">Value as text; <c>null</c> — the source clears the cell.</param>
/// <param name="Blockers">What it waits for; at least one.</param>
/// <param name="SourceEntityId">Source; <c>null</c> — a permit.</param>
/// <param name="MapId">Mapping or binding.</param>
public sealed record WaitingCell(
    WaitingCellAddress Cell, string? Value, IReadOnlyList<WaitingBlocker> Blockers, int? SourceEntityId = null, int? MapId = null);

/// <summary>A sheet whose approved months show the cell.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="CopyId">Copy of the sheet; <c>null</c> — the original.</param>
/// <param name="Periods">Its months.</param>
/// <param name="Shared">
/// The cell is a value without a month shown by these months (<c>DependentMonthsRule</c>); <c>false</c> — it belongs to the month
/// itself (<c>SourceMonthRule</c>).
/// </param>
public sealed record WaitingBlocker(int SheetDefId, long? CopyId, IReadOnlyList<int> Periods, bool Shared);
