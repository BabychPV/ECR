using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// The header of a document stays as it is while a month is approved; the months are reopened first (owner, 23.12). One rule and one
/// refusal for every way that writes the header: the header itself, the permit history of a header field, the move to another template
/// version. The permit history of a ROW follows the same rule with a text of its own: it is one history for all months of its sheet.
/// </summary>
/// <remarks>
/// The states must be read under the lock of the sheet states (<see cref="IDocumentDeletionStore.LockWorkflowFactsAsync"/>) in the
/// transaction of the write: an approval at the same moment either waits, or is seen here.
/// </remarks>
public static class HeaderApprovalRule
{
    /// <summary>Key of the text for the header.</summary>
    public const string MessageKey = "err.ECR-ACCS-0403.headerApprovedMonths";

    /// <summary>The header, and there are more approved months the person can't see.</summary>
    public const string AndHiddenMessageKey = "err.ECR-ACCS-0403.headerApprovedMonthsAndHidden";

    /// <summary>Key of the text for the permit history of a row.</summary>
    public const string RowPermitMessageKey = "err.ECR-ACCS-0403.rowPermitApprovedMonths";

    /// <summary>The same, and there are more approved months the person can't see.</summary>
    public const string RowPermitAndHiddenMessageKey = "err.ECR-ACCS-0403.rowPermitApprovedMonthsAndHidden";

    /// <summary>Only approved months the person can't see.</summary>
    public const string RowPermitHiddenMessageKey = "err.ECR-ACCS-0403.rowPermitHiddenMonths";

    /// <summary>An undo has a text of its own: there is no other date to choose.</summary>
    public const string RowPermitUndoMessageKey = "err.ECR-ACCS-0403.rowPermitUndoApprovedMonths";

    /// <summary>An undo, and there are more approved months the person can't see.</summary>
    public const string RowPermitUndoAndHiddenMessageKey = "err.ECR-ACCS-0403.rowPermitUndoApprovedMonthsAndHidden";

    /// <summary>An undo, only approved months the person can't see.</summary>
    public const string RowPermitUndoHiddenMessageKey = "err.ECR-ACCS-0403.rowPermitUndoHiddenMonths";

    /// <summary>
    /// Refuses when an approved month is affected, and names the sheets and months the person can see. Only hidden ones: the
    /// general refusal «submitted», which doesn't tell the state of a hidden sheet. States without force: <see cref="InForceAsync"/>.
    /// </summary>
    /// <param name="access">For the visibility of the sheets.</param>
    /// <param name="documents">For the template version of a month.</param>
    /// <param name="metadata">For the codes of the sheets.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="states">All states of its sheets, read under the lock.</param>
    /// <param name="affects">Whether the change reaches the month.</param>
    /// <param name="periods">What the periods of the project are; asked only by a refusal.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="AccessDeniedException"><c>ECR-ACCS-0403</c>.</exception>
    public static Task EnsureNoApprovedMonthAsync(
        IAccessDecisionService access, IDocumentStore documents, IMetadataCache metadata, AccessProfile profile, long documentId,
        IReadOnlyCollection<ApprovalState> states, Func<int, bool> affects, IPeriodStore periods, CancellationToken ct)
        => EnsureAsync(access, documents, metadata, profile, documentId, states, affects, sheetCode: null, MessageKey, periods, ct);

    /// <summary>
    /// The same for the permit history of a row: only the months of its own sheet, or of its own copy of the sheet; for months the
    /// person can't see it says that they exist. The sheet is found by
    /// its code: after a move «from a month» the earlier months have another version with other ids.
    /// </summary>
    /// <param name="access">For the visibility of the sheets.</param>
    /// <param name="documents">For the template version of a month.</param>
    /// <param name="metadata">For the codes of the sheets.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="states">All states of its sheets, read under the lock.</param>
    /// <param name="affects">Whether the change reaches the month.</param>
    /// <param name="sheetCode">Code of the row's sheet.</param>
    /// <param name="sheetCopyId">Its copy; <c>null</c> - the original.</param>
    /// <param name="undo">The last permit is taken back, not a new one added.</param>
    /// <param name="periods">What the periods of the project are; asked only by a refusal.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="AccessDeniedException"><c>ECR-ACCS-0403</c>.</exception>
    public static Task EnsureNoApprovedMonthOfRowAsync(
        IAccessDecisionService access, IDocumentStore documents, IMetadataCache metadata, AccessProfile profile, long documentId,
        IReadOnlyCollection<ApprovalState> states, Func<int, bool> affects, string sheetCode, long? sheetCopyId, bool undo, IPeriodStore periods,
        CancellationToken ct)
        => EnsureAsync(
            access, documents, metadata, profile, documentId, [.. states.Where(s => s.SheetCopyId == sheetCopyId)], affects, sheetCode,
            undo ? RowPermitUndoMessageKey : RowPermitMessageKey, periods, ct);

    /// <summary>
    /// The states without those of months whose template version has no submission and approval: they stay from an earlier version,
    /// hold nothing, and nobody could return such a month to work.
    /// </summary>
    /// <param name="documents">For the version of a month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="states">States of its sheets.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<ApprovalState>> InForceAsync(
        IDocumentStore documents, long documentId, IReadOnlyCollection<ApprovalState> states, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(states);

        var closing = states.Where(s => s.Status is DocumentStatus.Submitted or DocumentStatus.Approved).Select(s => s.PeriodKey).ToHashSet();
        var none = closing.Count == 0 ? null : await documents.GetWorkflowNonePeriodsAsync(documentId, closing, ct).ConfigureAwait(false);
        return none is not { Count: > 0 } ? [.. states] : [.. states.Where(s => !none.Contains(s.PeriodKey))];
    }

    private static async Task EnsureAsync(
        IAccessDecisionService access, IDocumentStore documents, IMetadataCache metadata, AccessProfile profile, long documentId,
        IReadOnlyCollection<ApprovalState> states, Func<int, bool> affects, string? sheetCode, string messageKey, IPeriodStore periods,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(affects);

        var approved = await InForceAsync(
            documents, documentId, [.. states.Where(s => s.Status == DocumentStatus.Approved && affects(s.PeriodKey))], ct).ConfigureAwait(false);
        if (approved.Count == 0)
        {
            return;
        }

        // First every approved month that is affected, seen or not: a role can be limited to some months of the same sheet.
        var (codes, names) = await SheetsAsync(documents, metadata, documentId, approved, ct).ConfigureAwait(false);
        if (sheetCode is not null)
        {
            // A state whose sheet is not in the version of its month can be the row's sheet: a doubt refuses.
            approved = [.. approved.Where(s => string.Equals(codes.GetValueOrDefault(s.SheetDefId, sheetCode), sheetCode, StringComparison.Ordinal))];
            if (approved.Count == 0)
            {
                return;
            }
        }

        var hidden = await DocumentSheetVisibility.HiddenStatesAsync(access, profile, documentId, approved, ct).ConfigureAwait(false);
        var months = approved.Except(hidden)
            .Select(s => (codes.GetValueOrDefault(s.SheetDefId) ?? sheetCode ?? s.SheetDefId.ToString(CultureInfo.InvariantCulture), s.PeriodKey))
            .ToList();
        var kind = months.Count == 0 ? null : await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false);
        if (sheetCode is null)
        {
            throw months.Count == 0 ? PatchDocumentHeaderHandler.Locked(EditDenyReason.DocumentSubmitted)
                : Refusal(months, names, hidden.Count == 0 ? messageKey : AndHiddenMessageKey, kind: kind);
        }

        var undo = messageKey == RowPermitUndoMessageKey;
        if (months.Count == 0)
        {
            // The person sees the row's sheet, only not these months: say that they exist and whom to ask, not which.
            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                "Not changed: approved months that the person can't see.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = undo ? RowPermitUndoHiddenMessageKey : RowPermitHiddenMessageKey,
                    ["reason"] = nameof(EditDenyReason.DocumentApproved),
                });
        }

        throw Refusal(months, names, hidden.Count == 0 ? messageKey : undo ? RowPermitUndoAndHiddenMessageKey : RowPermitAndHiddenMessageKey, kind: kind);
    }

    /// <summary>Codes of the sheets of the states by id, and their names by code. A move «from a month» leaves the earlier months on another version, with other sheet ids.</summary>
    private static async Task<(Dictionary<int, string> Codes, Dictionary<string, LocalizedText> Names)> SheetsAsync(
        IDocumentStore documents, IMetadataCache metadata, long documentId, IReadOnlyList<ApprovalState> states, CancellationToken ct)
    {
        var codes = new Dictionary<int, string>();
        var names = new Dictionary<string, LocalizedText>(StringComparer.Ordinal);
        foreach (var month in states.GroupBy(s => s.PeriodKey).OrderByDescending(g => g.Key))
        {
            if (month.All(s => codes.ContainsKey(s.SheetDefId)))
            {
                continue;
            }

            var version = await DocumentPeriodVersion.GetAsync(documents, documentId, month.Key, ct).ConfigureAwait(false);
            foreach (var sheet in (await metadata.GetAsync(version, ct).ConfigureAwait(false)).Sheets)
            {
                codes[sheet.Id] = sheet.Code;
                names.TryAdd(sheet.Code, sheet.NameL10n);
            }
        }

        return (codes, names);
    }

    /// <summary>The refusal: which sheets and months, and in the text what to do next.</summary>
    /// <param name="months">Code of the sheet and month. ⛔ Only of sheets and months the person may see.</param>
    /// <param name="names">Names of the sheets by code.</param>
    /// <param name="messageKey">The text: <see cref="MessageKey"/> or <see cref="RowPermitMessageKey"/>.</param>
    /// <param name="anyHidden">There are others the person may not see: they are "…".</param>
    /// <param name="kind">Kind of the periods of the project; <c>null</c> - months.</param>
    public static AccessDeniedException Refusal(
        IReadOnlyCollection<(string Sheet, int Period)> months, IReadOnlyDictionary<string, LocalizedText> names, string messageKey = MessageKey,
        bool anyHidden = false, PeriodKind? kind = null)
    {
        var sheets = Documents.NamedMonths.WithHidden(DependentMonthsRule.Describe(months, kind), anyHidden);
        return new AccessDeniedException(
            "ECR-ACCS-0403",
            $"Not changed while months are approved: {sheets}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
                ["reason"] = nameof(EditDenyReason.DocumentApproved),
                ["sheets"] = sheets,
                ["sheetNames"] = Documents.NamedMonths.WithHidden(DependentMonthsRule.Describe(months, names, kind), anyHidden),
            });
    }
}
