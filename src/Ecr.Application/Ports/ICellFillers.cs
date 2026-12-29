// src/Ecr.Application/Ports/ICellFillers.cs
namespace Ecr.Application.Ports;

/// <summary>What fills a cell without a person.</summary>
public enum CellFillerKind
{
    /// <summary>A formula of the column, of the row or of the cell, or a result of a methodology.</summary>
    Formula = 0,

    /// <summary>A binding of the cell to a source (<c>ext.CellSourceBinding</c>).</summary>
    Binding = 1,

    /// <summary>A field mapping with a target row (<c>ext.EntityFieldMap</c>).</summary>
    Mapping = 2,

    /// <summary>Time windows of the rows (<c>ext.RowWindowMap</c>): every row of the column.</summary>
    RowWindow = 3,

    /// <summary>An event mapping (<c>ext.SourceEventMap</c>): the column in the rows the events make.</summary>
    Events = 4,
}

/// <summary>One thing that fills a cell already.</summary>
/// <param name="ColumnDefId">Column.</param>
/// <param name="Column">Code of the column.</param>
/// <param name="RowKey">Row it fills; <c>null</c> - rows of the column.</param>
/// <param name="Kind">What it is.</param>
public sealed record CellFiller(int ColumnDefId, string Column, string? RowKey, CellFillerKind Kind);

/// <summary>A cell that more than one machine fills.</summary>
/// <param name="Column">Code of the column.</param>
/// <param name="RowKey">Row; <c>null</c> - the rows that the events make.</param>
/// <param name="Kinds">What fills it, each thing once: two mappings are named twice.</param>
public sealed record SharedCell(string Column, string? RowKey, IReadOnlyList<CellFillerKind> Kinds);

/// <summary>
/// Below a person exactly one machine writes a cell. Who sets up a second one is refused; the pairs from before that stay as they are.
/// </summary>
/// <remarks>
/// <see cref="FindAsync"/> reads without a lock. Who saves a filler takes <see cref="HoldAsync"/> in its transaction first and asks after it: of two people
/// in the same moment the second one waits and then sees what the first one has saved.
/// </remarks>
public interface ICellFillers
{
    /// <summary>
    /// Until the end of the open transaction nobody else sets up a filler in the table of these columns. ⛔ Order: the row of the template version first
    /// (a formula), then this one; the sources take only this one. Two commands.
    /// </summary>
    /// <param name="columnDefIds">Columns of one table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">Waited too long; nothing is saved.</exception>
    public Task HoldAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct);

    /// <summary>What fills the cells already, one line per column and kind. One command.</summary>
    /// <param name="columnDefIds">Columns.</param>
    /// <param name="rowKey">
    /// Row; <c>null</c> - whoever asks fills the rows of the whole column. Then the formulas of single rows are left out: a total beside such
    /// rows is another cell.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CellFiller>> FindAsync(IReadOnlyCollection<int> columnDefIds, string? rowKey, CancellationToken ct);

    /// <summary>The same for many cells of different rows, with the row that was asked in every line. One command.</summary>
    /// <param name="cells">Column and row.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CellFiller>> FindCellsAsync(IReadOnlyCollection<(int ColumnDefId, string RowKey)> cells, CancellationToken ct);

    /// <summary>
    /// Cells one source entity fills together with something else: pairs from before the check.
    /// Paused mappings and windows are left out, they write nothing now. One command.
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<SharedCell>> SharedOfSourceAsync(int sourceEntityId, CancellationToken ct);
}
