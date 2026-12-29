// src/Ecr.Application/Ports/ISubmittedSheetChangeStore.cs
namespace Ecr.Application.Ports;

/// <summary>Whose changes and since when; already authorised: only columns the reader sees.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Month of the sheet.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
/// <param name="SubmittedAt">Moment of the submission, UTC.</param>
/// <param name="ColumnDefIds">Columns, those of earlier versions of the template included.</param>
/// <param name="SharedColumns">Columns whose values are kept once a year, in another month.</param>
/// <param name="OtherMonths">Rows of year tables with months in rows that belong to another month: their changes are not of this sheet.</param>
public sealed record SubmittedSheetScope(
    long DocumentId, int SheetDefId, int PeriodKey, long? SheetCopyId, DateTime SubmittedAt, IReadOnlyList<int> ColumnDefIds,
    IReadOnlyList<CellChangeOwnerColumns>? SharedColumns, IReadOnlyList<RowOfTable>? OtherMonths = null)
{
    /// <summary>Of some columns of earlier versions it is not certain that they are among these: their changes are not read.</summary>
    public bool MayMissEntries { get; init; }
}

/// <summary>A row of the template by its key.</summary>
/// <param name="TableDefId">Table.</param>
/// <param name="RowKey">Key of the row.</param>
public sealed record RowOfTable(int TableDefId, string RowKey);

/// <summary>What tells cheaply whether anything came: read under the lock of the sheet.</summary>
/// <param name="DocumentRecords">Records of the journal in the months of the sheet, all sheets of the document; only grows.</param>
/// <param name="LastResultNote">The last history row about changed results of methodologies; <c>0</c> — none.</param>
/// <param name="ResultChanges">How many results changed after the row the caller knows.</param>
/// <param name="RowsWaitToAdd">New rows of the source that wait for the return of the sheet.</param>
/// <param name="RowsWaitToRemove">Rows the source has no more; they too wait for the return.</param>
/// <param name="TableRowRecords">
/// Records of the journal of rows for the tables of the sheet, in the months the rows are kept in; those of its other copies too. While this
/// number stays, <see cref="ISubmittedSheetChangeStore.CountRowRecordsAsync"/> stays as well.
/// </param>
public sealed record SubmittedSheetMark(
    long DocumentRecords, long LastResultNote, int ResultChanges, int RowsWaitToAdd, int RowsWaitToRemove, long TableRowRecords = 0);

/// <summary>Cells of one window of the journal.</summary>
/// <param name="Cells">The first of them.</param>
/// <param name="Count">How many there are in the window; for a call from a cursor only those it looked for, at most the page.</param>
/// <param name="ReadUpTo">Where the window ends; <c>null</c> — nothing is older, everything has been looked at.</param>
public sealed record SubmittedSheetCells(IReadOnlyList<CellChangeView> Cells, int Count, JournalPosition? ReadUpTo);

/// <summary>Place in the journal of cells, in its order: the moment, then the number.</summary>
/// <param name="At">Moment, UTC.</param>
/// <param name="Id">Number of the record.</param>
public readonly record struct JournalPosition(DateTime At, long Id);

/// <summary>
/// What changed in a sheet since it was submitted: the numbers the person who approves has to see before the decision.
/// </summary>
/// <remarks>
/// Every method is one command, whatever the number of cells. It reads the journal of changes on a connection of its own: under the
/// lock of the sheet every write into it is already committed.
/// </remarks>
public interface ISubmittedSheetChangeStore
{
    /// <summary>The mark: an index is read, no record of the journal.</summary>
    /// <param name="scope">Whose changes.</param>
    /// <param name="knownResultNote">The last history row about results the caller knows; <c>0</c> — none.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SubmittedSheetMark> ReadMarkAsync(SubmittedSheetScope scope, long knownResultNote, CancellationToken ct);

    /// <summary>Records of the journal that belong to the sheet; only grows. Indexes are read, no record of the journal.</summary>
    /// <param name="scope">Whose changes.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long> CountRecordsAsync(SubmittedSheetScope scope, CancellationToken ct);

    /// <summary>
    /// Records of the journal of rows that belong to the sheet, without its other copies: a row without a single value has no record in the
    /// journal of cells. Each record is looked up, so it is asked only when <see cref="SubmittedSheetMark.TableRowRecords"/> has changed.
    /// </summary>
    /// <param name="scope">Whose changes.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long> CountRowRecordsAsync(SubmittedSheetScope scope, CancellationToken ct);

    /// <summary>Cells, one entry per cell: the submitted value, the present one, the last change; newest first.</summary>
    /// <param name="scope">Whose changes.</param>
    /// <param name="take">How many cells.</param>
    /// <param name="window">How many records of the journal one call looks at: the price of a page.</param>
    /// <param name="after">Where the last call stopped; <c>null</c> — from the start.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SubmittedSheetCells> ReadCellsAsync(
        SubmittedSheetScope scope, int take, int window, JournalPosition? after, CancellationToken ct);
}
