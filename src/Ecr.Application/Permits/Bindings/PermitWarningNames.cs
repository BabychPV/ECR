using Ecr.Application.Localization;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.Bindings;

/// <summary>
/// fx-small-findings-2312 AC-6: the warning of "Update from permit" about cells that approved months show calls the sheets by their
/// names, in every language the names have (<c>months</c> in English, <c>months@ru</c> and so on); the client takes the one of its language.
/// </summary>
public static class PermitWarningNames
{
    /// <summary>Key of the warning that names the approved months.</summary>
    public const string ApprovedMonthsKey = "binding.warning.approvedMonths";

    /// <summary>The warning with the months written with the names of the sheets; another warning comes back as it was.</summary>
    /// <param name="issue">Warning of the service.</param>
    /// <param name="months">Sheet code and month that block the cells.</param>
    /// <param name="names">Names of the sheets by code. ⛔ Only of sheets the person may see; the others stay by code.</param>
    /// <param name="kind">Kind of the periods of the project; <c>null</c> - not known.</param>
    public static PermitBindingIssue Named(
        PermitBindingIssue issue, IReadOnlyCollection<(string Sheet, int Period)> months, IReadOnlyDictionary<string, LocalizedText> names,
        PeriodKind? kind = null)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(months);
        ArgumentNullException.ThrowIfNull(names);

        if (!string.Equals(issue.MessageKey, ApprovedMonthsKey, StringComparison.Ordinal) || months.Count == 0)
        {
            return issue;
        }

        var args = new Dictionary<string, string>(issue.Args, StringComparer.Ordinal);
        MessageNames.Store(args, "months", DependentMonthsRule.Describe(months, names, kind));

        return issue with { Args = args };
    }
}
