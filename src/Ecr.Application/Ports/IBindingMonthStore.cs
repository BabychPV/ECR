using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// fx-binding-change-marks-months: which months a change of a calculation binding can reach, and in which of them the numbers are
/// approved. Separate from <see cref="ICalculationBindingStore"/>: the binding may be new or switched off, so the question is about its
/// table, not about it.
/// </summary>
public interface IBindingMonthStore
{
    /// <summary>
    /// Calculated months of the documents that have one of the tables: the document has an instance of the table in that year (in a year layout it
    /// may exist only in the first month) and the month has a current run of the document or of its project. A month whose calculated
    /// values were saved when the year was archived is not returned: it shows the saved bindings. The state of the period is not looked at.
    /// </summary>
    /// <remarks>One reading of the instances for any number of tables: no index of them starts with the table.</remarks>
    /// <param name="tableDefIds">Tables of the bound columns.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per document and month, ordered by document and month.</returns>
    public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Approved sheets (the original and its copies) with the table that hold no bindings of their approval, in the months where the change
    /// can alter the number that is shown: the current run holds results of the output for the table. Every other approval keeps its number
    /// whatever changes (R4). Months saved with the archive are left out.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per sheet and month, by document and month.</returns>
    public Task<IReadOnlyList<ApprovedSheetNumbers>> ListApprovedWithNumbersAsync(BindingNumbersQuestion change, CancellationToken ct);

    /// <summary>
    /// Says that the results of these months are out of date until the next calculation: an entry at every sheet of the tables, in the
    /// caller's transaction. An approved sheet gets none, and neither does a month without a current run, unless a run of it is going on: its first calculation
    /// may have read the settings from before. The months are not queued here.
    /// </summary>
    /// <param name="tableDefIds">Tables whose settings changed.</param>
    /// <param name="months">Months of their documents that are calculated or being calculated.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many entries were written; 0 - no month is marked.</returns>
    public Task<int> MarkAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct);

    /// <summary>The same mark, by the same rule, for another reason: a new version of a methodology is in force in these months.</summary>
    /// <param name="tableDefIds">Tables that get results of the methodology.</param>
    /// <param name="months">Months of their documents, calculated or being calculated, in which the version is in force.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many entries were written; 0 - no month is marked.</returns>
    public Task<int> MarkPublishedAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct);

    /// <summary>
    /// The binding was switched on or off while the methodology fills another column of the table, or it has another condition: the results stay the
    /// same, so no calculation finds a change, but a cell of a submitted sheet is empty now or has a number. Writes the row of the history that counts them, in the
    /// caller's transaction, after the binding is saved.
    /// </summary>
    /// <remarks>
    /// Switched without another column: the calculation finds the change itself, and nothing is returned here. Of a changed condition only the rows
    /// count that met one of the two.
    /// </remarks>
    /// <param name="change">The changed binding.</param>
    /// <param name="now">Moment of the change (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The submitted sheets and months with such cells, for the entries of the journal behind their mark.</returns>
    public Task<IReadOnlyList<SubmittedSheetNumbers>> NoteSubmittedAsync(BindingNumbersQuestion change, DateTime now, CancellationToken ct);

    /// <summary>
    /// A calculation of a document that has one of the tables ran while a change was being saved: it may have read the settings from before the
    /// change, although it looks newer than the moment of the change.
    /// </summary>
    /// <param name="tableDefIds">Tables of the bound columns.</param>
    /// <param name="since">Moment of the change (UTC): a run that is current or still running and started then or later counts.</param>
    /// <param name="alsoRunning">Count every run that is still running, whenever it started.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> RunOverlapsAsync(IReadOnlyCollection<int> tableDefIds, DateTime since, bool alsoRunning, CancellationToken ct);

    /// <summary>
    /// The months that were being calculated during a change, a month that was never calculated before too: their run began before the end of the change
    /// and was not finished at its begin, so it may have read the settings from before. A month saved with the archive is not returned.
    /// </summary>
    /// <param name="tableDefIds">Tables of the bound columns.</param>
    /// <param name="since">Begin of the change (UTC).</param>
    /// <param name="until">Right after its commit (UTC): a run that began later has read the new settings.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per document and month, ordered by document and month.</returns>
    public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedDuringAsync(
        IReadOnlyCollection<int> tableDefIds, DateTime since, DateTime until, CancellationToken ct);
}

/// <summary>A calculated month of a document that has the table.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="PeriodEnd">Last day of the month: the version of a methodology is chosen by it.</param>
/// <param name="Approved">
/// All sheets with the tables, the originals and their copies, are approved in this month: their numbers are not calculated and the change
/// does not mark it.
/// </param>
/// <param name="ProjectId">Project of the document.</param>
public sealed record CalculatedTableMonth(long DocumentId, int PeriodKey, DateOnly PeriodEnd, bool Approved, int ProjectId = 0);

/// <summary>Whose numbers a change of a binding can alter.</summary>
/// <param name="TableDefId">Table of the bound column.</param>
/// <param name="ColumnDefId">Bound column.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="OutputCode">Output of the methodology.</param>
/// <param name="SwitchesOn">The binding starts to take part in the calculation: it is new or was switched off.</param>
/// <param name="Conditions">The binding stays active and has another condition: the old one and the new one.</param>
public sealed record BindingNumbersQuestion(
    int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, bool SwitchesOn, ChangedCondition? Conditions = null);

/// <summary>A changed condition of a binding.</summary>
/// <param name="Before">Until now.</param>
/// <param name="After">From now on.</param>
public sealed record ChangedCondition(string Before, string After);

/// <summary>An approved sheet in a month.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
/// <param name="PeriodKind">What the periods of its project are: the key of a quarter is not a month.</param>
public sealed record ApprovedSheetNumbers(
    long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId, PeriodKind PeriodKind = PeriodKind.Monthly);

/// <summary>A submitted sheet in a month whose cells are filled or emptied by a switched binding.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
/// <param name="SheetCode">Code of the sheet.</param>
/// <param name="TemplateVersionId">Its version.</param>
/// <param name="Numbers">How many cells.</param>
public sealed record SubmittedSheetNumbers(
    long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId, string SheetCode, int TemplateVersionId, int Numbers);
