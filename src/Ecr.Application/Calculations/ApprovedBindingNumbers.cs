using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: approvals from before the update that keeps the bindings of an approval (R4). Such a sheet still reads
/// the present bindings, so a change that would alter its number is refused; the way out is to return the sheets to work first.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ An approval that holds its bindings (<c>wf.ApprovalState.ApprovedBindingSetId</c>) never refuses: it goes on showing what was approved,
/// and a new binding acts for the months that are not approved (owner, 22.12). A sheet that is being submitted or approved meanwhile
/// takes its own bindings with the approval, so nothing is locked here.
/// </para>
/// <para>
/// "Would alter" is decided from what is stored: the current run of the month holds results of the output for the table. Whether the value
/// would come out the same is not looked at.
/// </para>
/// </remarks>
internal static class ApprovedBindingNumbers
{
    /// <summary>Key of the refusal.</summary>
    public const string MessageKey = "err.ECR-CALC-0422.bindingChangesApproved";

    /// <summary>How many months the refusal names.</summary>
    public const int Examples = 3;

    /// <summary>Approved months: a sheet and its copies in one month of one document count once.</summary>
    /// <param name="approved">Approved sheets.</param>
    public static int MonthsOf(IReadOnlyList<ApprovedSheetNumbers> approved)
        => approved.Select(s => (s.DocumentId, s.PeriodKey)).Distinct().Count();

    /// <summary>The first sheets as "document, month"; "(+)" - a copy of the sheet.</summary>
    /// <param name="approved">Approved sheets.</param>
    public static string ExamplesOf(IReadOnlyList<ApprovedSheetNumbers> approved)
        => string.Join("; ", approved.Take(Examples).Select(s => string.Create(
            CultureInfo.InvariantCulture,
            $"{s.DocumentId}{(s.SheetCopyId is null ? string.Empty : " (+)")}, {Named(s)}")));

    private static string Named(ApprovedSheetNumbers sheet) => ExportFileName.Period(sheet.PeriodKey, sheet.PeriodKind.ToString());

    /// <summary>The refusal: which output and column, how many approved months, the first of them and what to do.</summary>
    /// <param name="approved">Approved sheets, at least one.</param>
    /// <param name="outputCode">Output.</param>
    /// <param name="column">Column: the sentence shows its name, the answer keeps the code too.</param>
    /// <param name="sheetName">Name of the sheet: one table lies on one sheet, the copies share its name.</param>
    public static BusinessRuleException Refusal(
        IReadOnlyList<ApprovedSheetNumbers> approved, string outputCode, BoundColumnRef column, string sheetName)
    {
        var examples = string.Join("; ", approved.Take(Examples).Select(s => string.Create(
            CultureInfo.InvariantCulture,
            $"{sheetName}{(s.SheetCopyId is null ? string.Empty : " (+)")}, {s.DocumentId}, {Named(s)}")));
        var months = MonthsOf(approved);

        return new BusinessRuleException(
            ErrorCodes.MethodologyInvalid,
            $"The binding of output {outputCode} to column {column.Code} was not saved: it would change numbers in {months} approved months "
            + $"({examples}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = MessageKey,
                ["outputCode"] = outputCode,
                ["columnCode"] = column.Code,
                ["columnName"] = column.Header,
                ["count"] = months.ToString(CultureInfo.InvariantCulture),
                ["examples"] = examples,
            });
    }
}
