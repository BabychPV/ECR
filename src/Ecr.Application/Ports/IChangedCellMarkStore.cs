// src/Ecr.Application/Ports/IChangedCellMarkStore.cs
namespace Ecr.Application.Ports;

/// <summary>A submitted month of a sheet and the columns whose cells belong to it; already authorised.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="SubmittedAt">Moment of its submission, UTC.</param>
/// <param name="ColumnDefIds">Columns the reader sees, those of earlier versions of the template included.</param>
public sealed record SubmittedMonthColumns(int PeriodKey, DateTime SubmittedAt, IReadOnlyCollection<int> ColumnDefIds);

/// <summary>
/// The month a year sheet keeps whole tables with months in rows in. A row with a month belongs to that month, whatever month keeps it; the
/// other cells of this month belong to the month itself.
/// </summary>
/// <param name="PeriodKey">The month the tables are kept in.</param>
/// <param name="ColumnDefIds">Columns the reader sees in it.</param>
/// <param name="Rows">Every row with a month.</param>
public sealed record MonthOfKeptRows(int PeriodKey, IReadOnlyCollection<int> ColumnDefIds, IReadOnlyList<RowOfSubmittedMonth> Rows);

/// <summary>A row with a month of its own.</summary>
/// <param name="TableDefId">Table.</param>
/// <param name="RowKey">Row.</param>
/// <param name="SubmittedAt">Moment its month was submitted, UTC; <c>null</c> — the month isn't submitted.</param>
public sealed record RowOfSubmittedMonth(int TableDefId, string RowKey, DateTime? SubmittedAt);

/// <summary>A stored cell whose value isn't the submitted one.</summary>
/// <param name="PeriodKey">Month the value is kept in.</param>
/// <param name="TableCode">Table.</param>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="SubmittedValue">The submitted value in the storage format; <c>null</c> — the cell was empty.</param>
/// <param name="ChangedAt">The last change, UTC.</param>
/// <param name="Source">Code of the source the present value came from; <c>null</c> — calculated or written by the system.</param>
/// <param name="Order">Place of the cell on the sheet: table, row, column.</param>
public sealed record ChangedStoredCell(
    int PeriodKey, string TableCode, string RowKey, string ColumnCode, string? SubmittedValue, DateTime ChangedAt, string? Source,
    (int Table, int Row, int Column) Order);

/// <summary>A result of a methodology a cell may show: the number of the run of the submission and the present one.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="TableCode">Table.</param>
/// <param name="TableRowId">Row; its cells are in <see cref="ChangedCells.RowTexts"/> when the rule of the binding asks for them.</param>
/// <param name="RowKey">Key of the row.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="BindingId">Binding; of several for one cell the newest that has a number counts, as in the grid.</param>
/// <param name="MatchJson">Which rows the binding gives a number to.</param>
/// <param name="Submitted">The number of the submission; <c>null</c> — there was none.</param>
/// <param name="Present">The present number; <c>null</c> — there is none.</param>
/// <param name="ChangedAt">When the present run took over, UTC.</param>
/// <param name="Order">Place of the cell on the sheet.</param>
/// <param name="SubmittedUnclear">The numbers of the submission disagree: the cell showed none, an older binding didn't step in.</param>
/// <param name="PresentUnclear">The same for the present numbers.</param>
/// <param name="IsActive">
/// <c>false</c>: the binding is switched off and shows nothing now; where it alone had a number at the submission, it isn't known what the
/// cell showed then.
/// </param>
public sealed record ResultCandidate(
    int PeriodKey, string TableCode, long TableRowId, string RowKey, string ColumnCode, int BindingId, string MatchJson,
    decimal? Submitted, decimal? Present, DateTime ChangedAt, (int Table, int Row, int Column) Order,
    bool SubmittedUnclear = false, bool PresentUnclear = false, bool IsActive = true);

/// <summary>A result that can't be compared, if its cell shows it: that depends on the rule of the binding.</summary>
/// <param name="TableRowId">Row.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="MatchJson">Rule of the binding.</param>
public sealed record RuledResult(long TableRowId, int ColumnDefId, string MatchJson);

/// <summary>What one read of the marks brings.</summary>
/// <param name="Stored">Stored cells that differ.</param>
/// <param name="MoreStored">Only the newest records of the journal have been looked at.</param>
/// <param name="Results">Candidates of the cells whose result may differ.</param>
/// <param name="RowTexts">Row → column → text, for the rows whose bindings have a rule; the whole row of a year sheet, as the grid has it.</param>
/// <param name="ResultsNotCompared">
/// Cells with results whose submitted number isn't known: calculated again while the run of the submission isn't kept, or its results aren't;
/// or the binding, or a value its rule asks for, isn't what it was at the submission.
/// </param>
/// <param name="ResultsToCheck">Those without a kept run whose bindings all have a rule: whether the row meets one is still to be checked.</param>
public sealed record ChangedCells(
    IReadOnlyList<ChangedStoredCell> Stored, bool MoreStored, IReadOnlyList<ResultCandidate> Results,
    IReadOnlyDictionary<long, IReadOnlyDictionary<string, string?>> RowTexts, int ResultsNotCompared,
    IReadOnlyList<RuledResult>? ResultsToCheck = null);

/// <summary>The cells of a sheet whose value isn't the submitted one any more.</summary>
/// <remarks>
/// Two commands, whatever the number of months, cells and results: a cheap one that tells whether anything has come since the last read of
/// the same columns, by anybody, and only then the read itself. A binding with a rule adds the read of its rows, one per
/// month for all tables. Of several who ask at once, one reads.
/// </remarks>
public interface IChangedCellMarkStore
{
    /// <summary>Reads the marks.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
    /// <param name="months">Submitted months with their columns.</param>
    /// <param name="window">How many records of the journal are looked at: the price of the read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="kept">Tables with months in rows; <c>null</c> — the sheet has none, or no month of their rows is submitted.</param>
    public Task<ChangedCells> ReadChangedCellsAsync(
        long documentId, long? sheetCopyId, IReadOnlyList<SubmittedMonthColumns> months, int window, CancellationToken ct,
        MonthOfKeptRows? kept = null);
}
