using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ 29.11 (document-purge card, human about doc 100 "TEST b12 flow (delete after)": "Yes if you don't need it"):
/// deleting ONE document of any state with all its data — facts for the preview and the deletion itself.
/// A mirror of <see cref="IProjectPurgeStore"/> for a document: the project and neighboring documents stay.
/// </summary>
/// <remarks>
/// A separate port, not methods of <see cref="IDocumentDeletionStore"/>: draft deletion has about a dozen test fakes,
/// and each would have to implement a deletion it does not touch.
/// </remarks>
public interface IDocumentPurgeStore
{
    /// <summary>What will be deleted and what prevents it. <c>null</c> — there is no document.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="lockForDelete">
    /// <c>true</c> — in the deletion transaction: project and document rows under <c>UPDLOCK</c>, so that a parallel
    /// archiving or a new event map does not slip in between the check and the deletion.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DocumentPurgeFacts?> ReadFactsAsync(long documentId, bool lockForDelete, CancellationToken ct);

    /// <summary>
    /// Deletes the document with all its data: the document's jobs are cancelled, the approval history (events, submission snapshots), then
    /// the working data by the same <see cref="IDocumentDeletionStore.DeleteAsync"/> as draft deletion, — and the document
    /// row. Called inside the caller's transaction.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many cells were deleted and how many document jobs were cancelled.</returns>
    /// <exception cref="Errors.ConcurrencyConflictException">
    /// 409 <c>purgeConcurrentChange</c>: a row appeared in parallel that is not in the facts (FK 547) — the transaction
    /// is rolled back, nothing is deleted.
    /// </exception>
    public Task<ProjectPurgeResult> PurgeAsync(long documentId, CancellationToken ct);
}

/// <summary>Row counts that will disappear together with the document.</summary>
/// <param name="Cells">Cells.</param>
/// <param name="CalculationResults">Calculation results of the document (and of the document's runs).</param>
/// <param name="CalculationRuns">Runs of the document ITSELF (project runs stay).</param>
/// <param name="CalculationIssues">Calculation issues of the document.</param>
/// <param name="ApprovalEvents">Approval events.</param>
/// <param name="ApprovalStates">Sheet × period states.</param>
/// <param name="SubmissionSnapshots">Submission snapshots.</param>
/// <param name="ChatMessages">Table chat messages.</param>
public sealed record DocumentPurgeCounts(
    long Cells,
    long CalculationResults,
    long CalculationRuns,
    long CalculationIssues,
    long ApprovalEvents,
    long ApprovalStates,
    long SubmissionSnapshots,
    long ChatMessages);

/// <summary>Everything from which the handler decides whether the document can be deleted with its data, and what to show the person.</summary>
/// <param name="ProjectId">Document project.</param>
/// <param name="ProjectCode">Project code.</param>
/// <param name="ProjectStatus">Project state.</param>
/// <param name="ProjectIsArchiving">Project archiving is in progress.</param>
/// <param name="Code">Document key (the person types it to confirm).</param>
/// <param name="TemplateCode">Template code (may be <c>null</c> for documents before B74).</param>
/// <param name="Counts">Counts.</param>
/// <param name="DataMonths">Period keys (<c>yyyyMM</c>) with table instances of the document.</param>
/// <param name="ArchivedPeriodKeys">Keys of periods whose data was moved to the archive (<c>arc.*</c>, B69).</param>
/// <param name="Dependants">Other documents (of any project) that read this one (B80).</param>
/// <param name="EventMaps">Source event maps to this document (<c>ext.SourceEventMap</c>) — to be removed in Sources.</param>
/// <param name="ApprovedMonths">Keys of periods with approved sheets (deleted without return — into the log).</param>
public sealed record DocumentPurgeFacts(
    int ProjectId,
    string ProjectCode,
    ProjectStatus ProjectStatus,
    bool ProjectIsArchiving,
    string Code,
    string? TemplateCode,
    DocumentPurgeCounts Counts,
    IReadOnlyList<int> DataMonths,
    IReadOnlyList<int> ArchivedPeriodKeys,
    IReadOnlyList<ProjectPurgeDependant> Dependants,
    IReadOnlyList<ProjectPurgeDependant> EventMaps,
    IReadOnlyList<int> ApprovedMonths);
