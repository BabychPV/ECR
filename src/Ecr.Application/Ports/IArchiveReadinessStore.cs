using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (stage 7, §10.1–10.2): facts about a year's readiness for the archive and about waiving sheets from waiting
/// (<c>doc.SheetPeriodWaiver</c>).
/// </summary>
/// <remarks>
/// ⛔ "Expected sheet" — the same rule as in the campaign summary (<c>CampaignSummaryStore</c>): a composition row
/// (<c>IsIncluded</c>), the sheet exists in the period version (<c>PeriodSheetScope</c>), state is its own <c>wf.ApprovalState</c> row
/// (a copy is a separate sheet); a version sheet without submission and approval (<c>WorkflowMode = None</c>) is final. One SQL rule
/// for both reads (<c>SheetExpectation</c>), so the summary and the readiness do not diverge.
/// </remarks>
public interface IArchiveReadinessStore
{
    /// <summary>
    /// Project readiness facts in ONE query: sheets×periods not yet approved (with the "waived from waiting" mark),
    /// active "month opened for document" exceptions, recalculations of the project's documents queued or running, syncs
    /// of the project's streams queued or running.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="utcNow">Moment (for document exceptions).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ArchiveReadinessData> ReadAsync(int projectId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// States of the sheets of one project document for all project periods — for the check "only a not-submitted one can be waived".
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<SheetPeriodStatus>> DocumentSheetStatesAsync(int projectId, long documentId, CancellationToken ct);

    /// <summary>Document (and composition row) to waive from waiting; <c>null</c> = no such document.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="documentSheetId">Composition row; <c>null</c> = the whole document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SheetWaiverTarget?> FindTargetAsync(long documentId, long? documentSheetId, CancellationToken ct);

    /// <summary>Active waivers of the project's documents — with document number, sheet and author.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<SheetPeriodWaiverView>> ListActiveWaiversAsync(int projectId, CancellationToken ct);

    /// <summary>Waiver (tracked); <c>null</c> = none.</summary>
    /// <param name="waiverId">Identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SheetPeriodWaiver?> FindWaiverAsync(int waiverId, CancellationToken ct);

    /// <summary>Whether an active waiver for the same target (document, composition row, period) already exists.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="documentSheetId">Composition row; <c>null</c> = the whole document.</param>
    /// <param name="periodKey">Period; <c>null</c> = the whole year.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> ActiveWaiverExistsAsync(long documentId, long? documentSheetId, int? periodKey, CancellationToken ct);

    /// <summary>Adds the waiver to the unit of work.</summary>
    /// <param name="waiver">Waiver.</param>
    public void Add(SheetPeriodWaiver waiver);

    /// <summary>
    /// Candidates for automatic marking: active projects (not "archiving") whose year ended before
    /// <paramref name="periodEndBefore"/> — the exact "window closed" is computed by the window-resolver job.
    /// </summary>
    /// <param name="periodEndBefore">Bound: <c>PeriodEnd</c> earlier than this date.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> ListAutoArchiveCandidatesAsync(DateOnly periodEndBefore, CancellationToken ct);

    /// <summary>Discards unsaved context changes (between the projects of a job run).</summary>
    public void DiscardChanges();
}

/// <summary>State of a document sheet (composition row) for a period — by the rule of the expected one.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="DocumentName">Document number (<c>BusinessKey</c>).</param>
/// <param name="DocumentSheetId">Composition row (a copy has its own row).</param>
/// <param name="SheetCode">Sheet code of the period version.</param>
/// <param name="SheetName">Sheet name of the period version (or the copy's own name).</param>
/// <param name="CopyOrdinal">Sheet copy number; 1 = original.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Status">State: 0 = not submitted (draft, no state row), 1 = submitted, 2 = approved, 3 = rejected.</param>
/// <param name="NoWorkflow">Version without submission and approval: the sheet is final (<see cref="Status"/> = 2).</param>
/// <param name="Waived">Waived from waiting (only for a not-submitted one: 0 or 3).</param>
/// <param name="EverSubmitted">
/// ✎ 16.12 (owner decision): the sheet was submitted at least once — <c>wf.ApprovalState.SubmittedAt</c> is not empty. Submission sets
/// it, while return to work, withdrawal and rejection do not clear it, so a sheet returned to draft stays "submitted
/// once"; a sheet without a state row or without submission does not.
/// </param>
public sealed record SheetPeriodStatus(
    long DocumentId,
    string DocumentName,
    long DocumentSheetId,
    string SheetCode,
    LocalizedText SheetName,
    short CopyOrdinal,
    int PeriodKey,
    int Status,
    bool NoWorkflow,
    bool Waived,
    bool EverSubmitted = false)
{
    /// <summary>"Draft" state (not submitted; likewise without a state row).</summary>
    public const int DraftStatus = 0;

    /// <summary>"Submitted" state.</summary>
    public const int SubmittedStatus = 1;

    /// <summary>"Approved" state.</summary>
    public const int ApprovedStatus = 2;

    /// <summary>"Rejected" state.</summary>
    public const int RejectedStatus = 3;

    /// <summary>Currently not submitted: draft, no state row or rejected (whether it was submitted or not — <see cref="WasSubmitted"/>).</summary>
    public bool IsDraftOrRejected => Status is DraftStatus or RejectedStatus;

    /// <summary>
    /// The sheet was submitted at some point: a store mark or a state that cannot be reached without submission (submitted, approved, rejected).
    /// </summary>
    public bool WasSubmitted => EverSubmitted || Status is SubmittedStatus or ApprovedStatus or RejectedStatus;

    /// <summary>
    /// Returned for rework: was submitted, and is now a draft (return to work, withdrawal) or rejected.
    /// </summary>
    public bool IsReturned => IsDraftOrRejected && WasSubmitted;

    /// <summary>Submitted and not yet approved.</summary>
    public bool IsSubmittedNotApproved => Status == SubmittedStatus;
}

/// <summary>Year readiness facts read in one query.</summary>
/// <param name="Sheets">Sheets×periods not yet approved (approved and final ones are not returned).</param>
/// <param name="DocumentReopenPeriodKeys">Months of active "month opened for document" exceptions.</param>
/// <param name="RecalculationsActive">Recalculations of the project's documents queued or running.</param>
/// <param name="StreamSyncsActive">Syncs of the project's streams queued or running.</param>
public sealed record ArchiveReadinessData(
    IReadOnlyList<SheetPeriodStatus> Sheets,
    IReadOnlyList<int> DocumentReopenPeriodKeys,
    int RecalculationsActive,
    int StreamSyncsActive);

/// <summary>Document to waive from waiting.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="ProjectId">Document's project.</param>
/// <param name="BusinessKey">Document number.</param>
/// <param name="SheetIncluded">
/// The composition row belongs to the document and is enabled; for waiving the whole document — <c>true</c>.
/// </param>
public sealed record SheetWaiverTarget(long DocumentId, int ProjectId, string BusinessKey, bool SheetIncluded);

/// <summary>Active waiver — a list row.</summary>
/// <param name="Id">Identifier.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="DocumentName">Document number.</param>
/// <param name="DocumentSheetId">Composition row; <c>null</c> = the whole document.</param>
/// <param name="SheetCode">Sheet code (without the copy number); <c>null</c> = the whole document.</param>
/// <param name="SheetName">Sheet name in the catalog languages (or the copy's own name); empty dictionary = the whole document.</param>
/// <param name="CopyOrdinal">Sheet copy number; 1 = original and the whole document.</param>
/// <param name="PeriodKey">Period; <c>null</c> = the whole year.</param>
/// <param name="Reason">Reason.</param>
/// <param name="CreatedByName">Who waived; <c>null</c> = unknown.</param>
/// <param name="CreatedAt">When (UTC).</param>
public sealed record SheetPeriodWaiverView(
    int Id,
    long DocumentId,
    string DocumentName,
    long? DocumentSheetId,
    string? SheetCode,
    IReadOnlyDictionary<string, string> SheetName,
    short CopyOrdinal,
    int? PeriodKey,
    string Reason,
    string? CreatedByName,
    DateTime CreatedAt);

/// <summary>
/// ✎ project-window (stage 6/7, §10.1): notifications about a year's readiness for the archive. The implementation is mail
/// (<see cref="Projects.Archive.ArchiveReadinessMailNotifier"/>, portion 2, P2); "My tasks" is the next portion of stage 6.
/// </summary>
/// <remarks>
/// ⛔ Called only inside the marking transaction (<see cref="Projects.Archive.ProjectArchivingPorts.Notifier"/>), without
/// its own commit: the mail and the mark are committed together.
/// </remarks>
public interface IArchiveReadinessNotifier
{
    /// <summary>The project's window is closed and the year is not ready for the archive: list of sheets (returned for rework / submitted, not approved).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="projectCode">Project code.</param>
    /// <param name="readiness">Readiness assessment.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task NotReadyAsync(int projectId, string projectCode, Projects.Archive.ArchiveReadiness readiness, CancellationToken ct);

    /// <summary>The project was marked as archived automatically.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="projectCode">Project code.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ArchivedAsync(int projectId, string projectCode, CancellationToken ct);
}

/// <summary>
/// ✎ project-window (stage 7, §10.6 item 1): whether the years have already been moved to the archive (<c>itg.ArchiveRun</c>): a project for such a year is not
/// created or cloned.
/// </summary>
public interface IArchivedYearCheck
{
    /// <summary>
    /// Periods of the range that physically lie in the archive: the last completed run that covered the period (of any project —
    /// the partition is shared) — <c>ToArchive</c>.
    /// </summary>
    /// <param name="fromPeriodKey">First period (YYYYMM).</param>
    /// <param name="toPeriodKey">Last period (YYYYMM).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> ArchivedPeriodKeysAsync(int fromPeriodKey, int toPeriodKey, CancellationToken ct);
}
