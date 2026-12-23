// src/Ecr.Application/Ports/ISubmittedSheetChangeStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>Whose changes and since when; already authorised: only columns and tables the reader sees.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month of the sheet.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
/// <param name="SubmittedAt">Moment of the submission, UTC.</param>
/// <param name="ColumnDefIds">Columns, those of earlier versions of the template included.</param>
/// <param name="TableDefIds">Tables, the same way.</param>
/// <param name="SharedColumns">Columns whose values are kept once a year, in another month.</param>
public sealed record SubmittedSheetScope(
    long DocumentId, int PeriodKey, long? SheetCopyId, DateTime SubmittedAt, IReadOnlyList<int> ColumnDefIds,
    IReadOnlyList<int> TableDefIds, IReadOnlyList<CellChangeOwnerColumns>? SharedColumns);

/// <summary>How much changed since the submission.</summary>
/// <param name="Cells">Cells whose value differs from the submitted one (rows that are gone not counted).</param>
/// <param name="RowsAdded">Rows added.</param>
/// <param name="RowsRemoved">Rows removed.</param>
/// <param name="Records">Records of the journals: only grows, so it tells whether anything came since it was read.</param>
public sealed record SubmittedSheetTotals(int Cells, int RowsAdded, int RowsRemoved, long Records);

/// <summary>A row added or removed since the submission.</summary>
/// <param name="Change">The record of the journal of rows.</param>
/// <param name="Values">The last values of a removed row; empty for an added one, whose cells are in the list.</param>
public sealed record SubmittedSheetRow(RowChangeView Change, IReadOnlyList<RemovedRowValue> Values);

/// <summary>Value of a row at the moment it was removed.</summary>
/// <param name="ColumnCode">Column.</param>
/// <param name="ColumnHeaderL10n">Its title.</param>
/// <param name="Value">The value, as in the journal of changes.</param>
public sealed record RemovedRowValue(string? ColumnCode, LocalizedText? ColumnHeaderL10n, string Value);

/// <summary>
/// What changed in a sheet since it was submitted: the numbers the person who approves has to see before the decision.
/// </summary>
/// <remarks>
/// Every method is a constant number of commands, whatever the number of cells. It reads the journals of changes on a connection of
/// its own: under the lock of the sheet every write into it is already committed.
/// </remarks>
public interface ISubmittedSheetChangeStore
{
    /// <summary>The totals.</summary>
    public Task<SubmittedSheetTotals> CountAsync(SubmittedSheetScope scope, CancellationToken ct);

    /// <summary>Rows, removed ones first, then by number of the record, newest first.</summary>
    /// <param name="scope">Whose changes.</param>
    /// <param name="take">How many.</param>
    /// <param name="after">The last row given out; <c>null</c> — from the start.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<SubmittedSheetRow>> ReadRowsAsync(
        SubmittedSheetScope scope, int take, (bool Removed, long Id)? after, CancellationToken ct);

    /// <summary>Cells, one entry per cell: the submitted value, the present one, the last change; newest first.</summary>
    /// <param name="scope">Whose changes.</param>
    /// <param name="take">How many.</param>
    /// <param name="after">The last cell given out; <c>null</c> — from the start.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<CellChangeView>> ReadCellsAsync(
        SubmittedSheetScope scope, int take, (DateTime At, long Id)? after, CancellationToken ct);
}
