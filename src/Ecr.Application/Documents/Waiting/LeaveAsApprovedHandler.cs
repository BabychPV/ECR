// src/Ecr.Application/Documents/Waiting/LeaveAsApprovedHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Waiting;

/// <summary>The decision about values that wait for approved periods: one of these periods, by whose right it is made.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Stamp">The stamp of the issue the person has seen.</param>
/// <param name="Left"><c>true</c> — leave the approved values; <c>false</c> — take that decision back.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
public sealed record LeaveAsApprovedRequest(int SheetDefId, int PeriodKey, string Stamp, bool Left, long? SheetCopyId = null);

/// <summary>
/// "Leave as approved": hides the line about the values of a source that wait for an approved period. Changes no value and no state.
/// </summary>
/// <remarks>
/// The other answer to the question that a reopening answers, so the right is the same check. The decision is about the values the person
/// saw: it is over when the source brings another one or the approved one is another. No lock of the sheet: after a reopening the values are
/// written whatever was decided.
/// </remarks>
public sealed class LeaveAsApprovedHandler(
    WaitingIssues issues, IWaitingValueStore store, IAccessDecisionService access, IDocumentStore documents, IWorkflowStore workflow,
    IUnitOfWork uow, ICurrentUser currentUser, IClock clock)
{
    /// <summary>Records the decision or takes it back.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="request">Decision.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task HandleAsync(long documentId, LeaveAsApprovedRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot decide about waiting values.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });
        var period = PeriodKey.Parse(request.PeriodKey);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);
        await DocumentVisibility
            .RequireSheetVisibleAsync(documents, access, profile, documentId, request.SheetDefId, period, ct).ConfigureAwait(false);
        if (request.SheetCopyId is { } copy
            && !await documents.HasSheetCopyAsync(documentId, request.SheetDefId, copy, ct).ConfigureAwait(false))
        {
            throw DocumentVisibility.SheetNotInDocument(documentId, request.SheetDefId);
        }

        if (!await ReopenDocumentHandler.MayReturnAsync(access, documents, profile, documentId, ct).ConfigureAwait(false))
        {
            throw ReopenDocumentHandler.PermissionDenied();
        }

        var decision = await access
            .CanReopenOfAsync(profile, documentId, request.SheetDefId, period, request.SheetCopyId, ct).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            // The sheet is not approved any more: there is nothing to leave, the person looks again.
            throw decision.Reason == EditDenyReason.BusinessRule && !profile.IsIntegrationWriter
                ? Changed(WaitingMatch.ApprovalChanged)
                : await ReopenDocumentHandler
                    .ReopenDeniedAsync(documents, documentId, request.SheetDefId, request.SheetCopyId, decision, ct).ConfigureAwait(false);
        }

        var inPlaceOf = await access.OwnerInWhosePlaceAsync(
            profile, documentId,
            own => ReopenDocumentHandler.MayReopenAsync(access, documents, own, documentId, (request.SheetDefId, request.SheetCopyId), period, ct))
            .ConfigureAwait(false);

        var blocking = new WaitingBlockingPeriod(request.SheetDefId, request.SheetCopyId, period.Value);
        await uow.WriteDocumentAsync(access, profile, documentId,
            async innerCt =>
            {
                var (match, seen, cells) = await issues
                    .MatchAsync(profile, documentId, blocking, request.Stamp, left: !request.Left, innerCt)
                    .ConfigureAwait(false);
                if (seen is null)
                {
                    throw Changed(match);
                }

                // A source may bring another value between the reading and here: each value is compared once more as it is saved.
                var now = clock.UtcNow;
                if (await store.LeaveAsync(cells, userId, request.Left ? now : null, innerCt).ConfigureAwait(false) != cells.Count)
                {
                    throw Changed(WaitingMatch.SourceChanged);
                }

                // The answer closes the question on every sheet that holds the values back, so the history of each of them says so, once.
                foreach (var sheet in seen.Held.GroupBy(h => (h.SheetDefId, h.CopyId)))
                {
                    var own = sheet.Contains(blocking) ? blocking.PeriodKey : sheet.Max(h => h.PeriodKey);
                    await workflow
                        .AddEventAsync(
                            ApprovalEvent.WaitingValuesDecided(
                                documentId, sheet.Key.SheetDefId, own, sheet.Key.CopyId, request.Left, cells.Count, userId, now)
                                .InPlaceOf(inPlaceOf),
                            innerCt)
                        .ConfigureAwait(false);
                }

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    private static ConcurrencyConflictException Changed(WaitingMatch match)
        => new(
            ErrorCodes.DocumentSubmitted,
            $"The values that wait are others than those the person has seen: {match}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = match switch
                {
                    WaitingMatch.SourceChanged => "err.ECR-DOC-0409.waitingSourceChanged",
                    WaitingMatch.ApprovalChanged => "err.ECR-DOC-0409.waitingApprovalChanged",
                    WaitingMatch.AlreadyDecided => "err.ECR-DOC-0409.waitingAlreadyDecided",
                    _ => "err.ECR-DOC-0409.waitingListChanged",
                },
            });
}
