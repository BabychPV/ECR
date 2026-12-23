using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents;

/// <summary>
/// The header of a document stays as it is while a month is approved; the months are reopened first (owner, 23.12). One rule and one
/// refusal for every way that writes the header: the header itself, the permit history of a header field, the move to another template
/// version.
/// </summary>
/// <remarks>
/// The states must be read under the lock of the sheet states (<see cref="IDocumentDeletionStore.LockWorkflowFactsAsync"/>) in the
/// transaction of the write: an approval at the same moment either waits, or is seen here.
/// </remarks>
public static class HeaderApprovalRule
{
    /// <summary>Key of the text.</summary>
    public const string MessageKey = "err.ECR-ACCS-0403.headerApprovedMonths";

    /// <summary>
    /// Refuses when an approved month is affected, and names the sheets and months the person can see. Only hidden ones: the
    /// general refusal «submitted», which doesn't tell the state of a hidden sheet.
    /// </summary>
    /// <param name="access">For the visibility of the sheets.</param>
    /// <param name="documents">For the template version of a month.</param>
    /// <param name="metadata">For the codes of the sheets.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="states">All states of its sheets, read under the lock.</param>
    /// <param name="affects">Whether the change reaches the month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="AccessDeniedException"><c>ECR-ACCS-0403</c>.</exception>
    public static async Task EnsureNoApprovedMonthAsync(
        IAccessDecisionService access, IDocumentStore documents, IMetadataCache metadata, AccessProfile profile, long documentId,
        IReadOnlyCollection<ApprovalState> states, Func<int, bool> affects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(affects);

        var approved = states.Where(s => s.Status == DocumentStatus.Approved && affects(s.PeriodKey)).ToList();
        if (approved.Count == 0)
        {
            return;
        }

        var hidden = await DocumentSheetVisibility.HiddenStatesAsync(access, profile, documentId, approved, ct).ConfigureAwait(false);
        var visible = approved.Except(hidden).ToList();
        if (visible.Count == 0)
        {
            throw PatchDocumentHeaderHandler.Locked(EditDenyReason.DocumentSubmitted);
        }

        // A move «from a month» leaves the earlier months on another version, with other sheet ids.
        var codes = new Dictionary<int, string>();
        foreach (var month in visible.GroupBy(s => s.PeriodKey).OrderByDescending(g => g.Key))
        {
            if (month.All(s => codes.ContainsKey(s.SheetDefId)))
            {
                continue;
            }

            var version = await DocumentPeriodVersion.GetAsync(documents, documentId, month.Key, ct).ConfigureAwait(false);
            foreach (var sheet in (await metadata.GetAsync(version, ct).ConfigureAwait(false)).Sheets)
            {
                codes[sheet.Id] = sheet.Code;
            }
        }

        throw Refusal(visible.Select(s => (
            codes.GetValueOrDefault(s.SheetDefId) ?? s.SheetDefId.ToString(CultureInfo.InvariantCulture), s.PeriodKey)));
    }

    /// <summary>The refusal: which sheets and months, and in the text what to do next.</summary>
    /// <param name="months">Code of the sheet and month.</param>
    public static AccessDeniedException Refusal(IEnumerable<(string Sheet, int Period)> months)
    {
        var sheets = DependentMonthsRule.Describe(months);
        return new AccessDeniedException(
            "ECR-ACCS-0403",
            $"The header of the document stays while months are approved: {sheets}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = MessageKey,
                ["reason"] = nameof(EditDenyReason.DocumentApproved),
                ["sheets"] = sheets,
            });
    }
}
