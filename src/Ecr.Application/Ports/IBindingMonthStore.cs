namespace Ecr.Application.Ports;

/// <summary>
/// fx-binding-change-marks-months: which months a change of a calculation binding can reach, and in which of them the numbers are
/// approved. Separate from <see cref="ICalculationBindingStore"/>: the binding may be new or switched off, so the question is about its
/// table, not about it.
/// </summary>
public interface IBindingMonthStore
{
    /// <summary>
    /// Calculated months of the documents that have the table: the document has an instance of the table in that year (in a year layout it
    /// may exist only in the first month) and the month has a current run of the document or of its project. A month whose calculated
    /// values were saved when the year was archived is not returned: it shows the saved bindings. The state of the period is not looked at.
    /// </summary>
    /// <param name="tableDefId">Table of the bound column.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per document and month, ordered by document and month.</returns>
    public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(int tableDefId, CancellationToken ct);

    /// <summary>
    /// Submitted and approved sheets (the original and its copies) with the table, in the months where the change can alter a number that is
    /// shown today: the current run holds results of the output for the table. Months saved with the archive are left out.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per sheet and month; approved sheets first, then by document and month.</returns>
    public Task<IReadOnlyList<SignedSheetMonth>> ListSignedWithNumbersAsync(BindingNumbersQuestion change, CancellationToken ct);

    /// <summary>
    /// A calculation of a document that has the table ran while a change was being saved: it may have read the settings from before the
    /// change, although it looks newer than the moment of the change.
    /// </summary>
    /// <param name="tableDefId">Table of the bound column.</param>
    /// <param name="since">Moment of the change (UTC): a run that is current or still running and started then or later counts.</param>
    /// <param name="alsoRunning">Count every run that is still running, whenever it started.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> RunOverlapsAsync(int tableDefId, DateTime since, bool alsoRunning, CancellationToken ct);

    /// <summary>
    /// Approved months of the tables to which a publication has just added bindings: the newest <paramref name="added"/> bindings of the
    /// methodology. One statement, at most <paramref name="max"/> lines.
    /// </summary>
    /// <param name="methodologyId">Published methodology.</param>
    /// <param name="added">How many bindings the publication added.</param>
    /// <param name="max">Most lines to return.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One line per added binding whose table has an approved month.</returns>
    public Task<IReadOnlyList<AddedBindingApprovedMonths>> ListApprovedOfAddedAsync(
        int methodologyId, int added, int max, CancellationToken ct);
}

/// <summary>A calculated month of a document that has the table.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="PeriodEnd">Last day of the month: the version of a methodology is chosen by it.</param>
/// <param name="Approved">
/// The original sheet with the table is approved in this month: its numbers are not calculated and the change does not mark it.
/// </param>
public sealed record CalculatedTableMonth(long DocumentId, int PeriodKey, DateOnly PeriodEnd, bool Approved);

/// <summary>Whose numbers a change of a binding can alter.</summary>
/// <param name="TableDefId">Table of the bound column.</param>
/// <param name="ColumnDefId">Bound column.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="OutputCode">Output of the methodology.</param>
/// <param name="SwitchesOn">The binding starts to take part in the calculation: it is new or was switched off.</param>
public sealed record BindingNumbersQuestion(
    int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, bool SwitchesOn);

/// <summary>A submitted or approved sheet in a month.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
/// <param name="Approved"><c>true</c> - approved; <c>false</c> - submitted, so it can be approved at any moment.</param>
/// <param name="TemplateVersionId">Template version of the sheet.</param>
public sealed record SignedSheetMonth(
    long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId, bool Approved, int TemplateVersionId);

/// <summary>A binding added by a publication and the approved months of its table.</summary>
/// <param name="TableCode">Table.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="ApprovedMonths">Approved months (document and month) of the table.</param>
/// <param name="WithNumbers">Those of them whose current run holds results of the output: the shown number changes at once.</param>
/// <param name="Examples">The first months as text: document and month.</param>
public sealed record AddedBindingApprovedMonths(
    string TableCode, string ColumnCode, string OutputCode, int ApprovedMonths, int WithNumbers, string Examples);
