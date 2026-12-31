using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.SourceRefresh;

/// <summary>Whether the person may ask for the newest values of the sources, and how old the present ones are.</summary>
/// <param name="Available">The action would be accepted now.</param>
/// <param name="DeniedKey">Catalogue key of the reason; <c>null</c> - available.</param>
/// <param name="LastValuesAt">When the last values of the sources came (UTC); <c>null</c> - unknown.</param>
public sealed record SourceRefreshOptionDto(bool Available, string? DeniedKey, DateTime? LastValuesAt);

/// <summary>The refresh that was started or joined.</summary>
/// <param name="JobId">Job to follow.</param>
/// <param name="Joined">Somebody had asked already: this press joined his refresh.</param>
public sealed record SourceRefreshStartedDto(string JobId, bool Joined);

/// <summary>
/// "Get the newest values of the source" on an open or submitted sheet: starts <see cref="ISourceRefreshJob"/> for the document and the month,
/// or joins the one that is waiting or running.
/// </summary>
/// <remarks>
/// Who may ask: whoever may edit the sheet or decide about it (decision of the owner, 21.12). The right to manage integrations is not needed:
/// the sources and the time range follow from the document, the person chooses neither.
/// </remarks>
public sealed class RefreshFromSourceHandler(
    IBackgroundJobScheduler jobs, ISourceRefreshStore store, IAccessDecisionService access, IDocumentStore documents, IPeriodStore periods,
    IWorkflowStore workflow, IUnitOfWork uow, ICurrentUser currentUser, IClock clock)
{
    /// <summary>Right to see the document, as for its recalculation.</summary>
    public const string Permission = RecalculateDocumentHandler.Permission;

    /// <summary>The person takes no part in the work on the sheet.</summary>
    public const string NotParticipantKey = "err.ECR-ACCS-0403.sourceRefreshNotParticipant";

    /// <summary>The month is closed or not open yet.</summary>
    public const string PeriodNotOpenKey = "err.ECR-DOC-0409.sourceRefreshPeriodNotOpen";

    /// <summary>The sheet is approved.</summary>
    public const string ApprovedKey = "err.ECR-DOC-0409.sourceRefreshApproved";

    /// <summary>No source feeds the document in this month.</summary>
    public const string NoSourcesKey = "err.ECR-DOC-0422.sourceRefreshNoSources";

    /// <summary>Whether the action is possible, for the menu.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet on the screen.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<SourceRefreshOptionDto> GetAsync(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, CancellationToken ct)
    {
        var (_, status, participant) = await SubjectAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        var facts = await store.FeedsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        var denied = !participant
            ? NotParticipantKey
            : await DenialAsync(documentId, periodKey, status, ct).ConfigureAwait(false) ?? (facts.HasSources ? null : NoSourcesKey);
        return new SourceRefreshOptionDto(denied is null, denied, facts.LastValuesAt);
    }

    /// <summary>Starts the refresh or joins it.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet on the screen: its state and the rights on it decide, its history names the person.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="AccessDeniedException">The person neither edits the sheet nor decides about it.</exception>
    /// <exception cref="ConcurrencyConflictException">The sheet is approved, or the month is not open.</exception>
    /// <exception cref="BusinessRuleException">No source feeds the document.</exception>
    public async Task<SourceRefreshStartedDto> HandleAsync(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, CancellationToken ct)
    {
        var (profile, status, participant) = await SubjectAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        var userId = profile.UserId;
        if (!participant)
        {
            throw new AccessDeniedException(
                ErrorCodes.AccessDenied, "Only those who edit the sheet or decide about it may ask for the newest values of the source.",
                Details(messageKey: NotParticipantKey, periodKey));
        }

        if (await DenialAsync(documentId, periodKey, status, ct).ConfigureAwait(false) is { } denied)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted, "The values of the source cannot be written into this month.", Details(messageKey: denied, periodKey));
        }

        if (!(await store.FeedsAsync(documentId, periodKey, ct).ConfigureAwait(false)).HasSources)
        {
            throw new BusinessRuleException(
                ErrorCodes.DocumentCompositionInvalid, "No source feeds the document in this month.", Details(messageKey: NoSourcesKey, periodKey));
        }

        var target = SourceRefreshTarget.Of(documentId, periodKey);
        if (await store.FindLiveAsync(documentId, periodKey, wholeYear: false, ct).ConfigureAwait(false) is { } running)
        {
            await jobs.MarkAskedAsync(running.JobId, userId, ct).ConfigureAwait(false);
            return new SourceRefreshStartedDto(running.JobId, Joined: true);
        }

        var now = clock.UtcNow;

        var inPlaceOf = await access.OwnerInWhosePlaceAsync(
            profile, documentId, own => access.TakesPartInSheetAsync(own, documentId, sheetDefId, PeriodKey.Parse(periodKey), sheetCopyId, ct))
            .ConfigureAwait(false);

        // The line first: a refresh nobody can see the author of is worse than a line about one that could not be queued.
        await uow.WriteDocumentAsync(
            access, profile, documentId,
            async innerCt =>
            {
                await workflow.AddEventAsync(
                    ApprovalEvent.SourceRefreshRequested(documentId, sheetDefId, periodKey, sheetCopyId, status, userId, now)
                        .InPlaceOf(inPlaceOf), innerCt)
                    .ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // Two presses in the same moment: the queue merges them into one job, at the latest at the next step of the one that runs already.
        var jobId = await jobs
            .EnqueueCoalescedAsync<ISourceRefreshJob>(target, new SourceRefreshRequest(documentId, periodKey, now), ct, userId)
            .AskedByAsync(jobs, userId, ct)
            .ConfigureAwait(false);
        return new SourceRefreshStartedDto(jobId, Joined: false);
    }

    private async Task<(AccessProfile Profile, DocumentStatus Status, bool Participant)> SubjectAsync(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, CancellationToken ct)
    {
        var key = PeriodKey.Parse(periodKey);
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, Permission, ct).ConfigureAwait(false);
        if (!await documents.HasSheetAsync(documentId, sheetDefId, ct).ConfigureAwait(false)
            || (sheetCopyId is { } copy && !await documents.HasSheetCopyAsync(documentId, sheetDefId, copy, ct).ConfigureAwait(false)))
        {
            throw DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
        }

        await DocumentVisibility.RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct).ConfigureAwait(false);
        var sheets = await workflow.GetSheetsAsync(documentId, key, ct).ConfigureAwait(false);
        var state = sheets.FirstOrDefault(s => s.SheetDefId == sheetDefId && s.SheetCopyId == sheetCopyId);
        return (
            profile, state?.Status ?? DocumentStatus.Draft,
            await access.TakesPartInSheetAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false));
    }

    private async Task<string?> DenialAsync(long documentId, int periodKey, DocumentStatus status, CancellationToken ct)
        => status == DocumentStatus.Approved
            ? ApprovedKey
            : (await periods.FindPeriodStateAsync(documentId, periodKey, ct).ConfigureAwait(false) is PeriodState.Open or PeriodState.Grace)
                ? null
                : PeriodNotOpenKey;

    private static Dictionary<string, object?> Details(string messageKey, int periodKey) => new(StringComparer.Ordinal)
    {
        ["messageKey"] = messageKey,
        ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
    };
}
