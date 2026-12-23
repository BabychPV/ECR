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

/// <summary>The decision about the waiting values of one approved sheet and period.</summary>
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
/// saw: others stay an issue, and a value the source changes later becomes one again. No lock of the sheet: a period reopened meanwhile
/// makes the decision void by itself.
/// </remarks>
public sealed class LeaveAsApprovedHandler(
    WaitingIssues issues, IWaitingValueStore store, IAccessDecisionService access, IDocumentStore documents, IWorkflowStore workflow,
    IUnitOfWork uow, ICurrentUser currentUser, IClock clock)
{
    /// <summary>Catalogue key: the values are others than those the person has seen.</summary>
    public const string ChangedKey = "err.ECR-DOC-0409.waitingValuesChanged";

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
                ? Changed()
                : ReopenDocumentHandler.ReopenDenied(request.SheetDefId, decision);
        }

        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
                var (seen, approvedAt) = await issues
                    .FindOneAsync(profile, documentId, request.SheetDefId, request.SheetCopyId, period.Value, left: !request.Left, innerCt)
                    .ConfigureAwait(false);
                if (seen is null || !string.Equals(seen.StampOf(), request.Stamp, StringComparison.Ordinal))
                {
                    throw Changed();
                }

                // Never earlier than the approval it answers, also when the clocks of two nodes differ.
                var now = clock.UtcNow;
                DateTime? leftAt = !request.Left ? null : approvedAt >= now ? approvedAt.Value.AddMilliseconds(1) : now;

                // A source may bring another value between the reading and here: each value is compared once more as it is saved.
                if (await store.LeaveAsync(seen.Values, userId, leftAt, innerCt).ConfigureAwait(false) != seen.Values.Count)
                {
                    throw Changed();
                }

                await workflow
                    .AddEventAsync(
                        ApprovalEvent.WaitingValuesDecided(
                            documentId, request.SheetDefId, period.Value, request.SheetCopyId, request.Left, seen.Values.Count, userId, now),
                        innerCt)
                    .ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    private static ConcurrencyConflictException Changed()
        => new(
            ErrorCodes.DocumentSubmitted,
            "The values that wait are others than those the person has seen.",
            new Dictionary<string, object?> { ["messageKey"] = ChangedKey });
}
