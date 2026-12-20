// src/Ecr.Application/Ports/IApprovalQueueStore.cs
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Reads for the "For approval" queue (FR-12.5): candidates are submitted sheets; whether the current user may approve
/// them is decided by the handler with the rule <c>EditRules.CanApprove</c> (the same as in approval).
/// </summary>
public interface IApprovalQueueStore
{
    /// <summary>
    /// Projects where approval is possible at all (not archived and not being archived), with the template code.
    /// The table is small: one query, no per-project calls.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ApprovalQueueProject>> ListProjectsAsync(CancellationToken ct);

    /// <summary>All current approval routes with steps and step role codes — in one call.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<ApprovalQueueRoutes> ListActiveRoutesAsync(CancellationToken ct);

    /// <summary>
    /// Submitted sheets of projects <paramref name="projectIds"/> by submission age (oldest first), after
    /// <paramref name="after"/>, at most <paramref name="take"/>.
    /// </summary>
    /// <param name="projectIds">Projects whose documents the caller sees.</param>
    /// <param name="requireIncludedSheet">
    /// The sheet must be part of the document (<c>IsIncluded</c>) — only for a reader with restrictions below the project
    /// (like <c>RequireSheetVisibleAsync</c>); without restrictions it is not checked, as in approval.
    /// </param>
    /// <param name="after">Cursor (exclusive); <c>null</c> = from the start.</param>
    /// <param name="take">Page size.</param>
    /// <param name="participatedDocumentIds">
    /// D-444 (AN-131): documents opened to the caller by a participant grant are candidates IN ADDITION to projects
    /// <paramref name="projectIds"/>; empty = projects only (the previous predicate).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3a, AC-12): the same plus the caller's OWN documents in owner-mode projects where they see
    /// only their own (<paramref name="owned"/>) — in the same query. Legacy calls the overload without them.
    /// </summary>
    /// <param name="projectIds">The caller's "full" projects.</param>
    /// <param name="requireIncludedSheet">The sheet is part of the document (see the overload without <paramref name="owned"/>).</param>
    /// <param name="after">Cursor (exclusive); <c>null</c> = from the start.</param>
    /// <param name="take">Page size.</param>
    /// <param name="participatedDocumentIds">Documents with a grant (D-444).</param>
    /// <param name="owned">"Own documents only" projects and the owner.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ApprovalQueueCandidate>> ListSubmittedAsync(
        IReadOnlyCollection<int> projectIds, bool requireIncludedSheet, ApprovalQueueCursor? after, int take,
        IReadOnlyCollection<long> participatedDocumentIds, OwnedDocumentsScope owned, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, AC-17): handovers where <paramref name="userId"/> is the assignee (level ≥ <c>Write</c>; including expired
    /// or with an invalid delegator), in the page's documents: the queue does not offer a person their own work.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <param name="documentIds">Candidate documents.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<Security.ParticipationGrant>>> ListOwnWorkAsync(
        int userId, IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>
    /// ✎ B79 (Q13): which of the given state rows of the queue page carry the "recalculated after submission" mark — the same
    /// rule as <c>sheets[].recalculatedAfterSubmission</c> of the document card (journal record
    /// <c>SheetRecalc / RecalculatedAfterSubmission</c>, later than the last submission). ONE query per page.
    /// </summary>
    /// <param name="stateIds">State keys (<see cref="ApprovalQueueCandidate.StateId"/>) of the page rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Subset of <paramref name="stateIds"/> with the mark.</returns>
    public Task<IReadOnlySet<long>> ListRecalculatedAfterSubmissionAsync(
        IReadOnlyCollection<long> stateIds, CancellationToken ct);

    /// <summary>
    /// ✎ D-449 ("Returned for rework" in "My tasks"): sheets returned for rework — rejected by the approver
    /// (<c>Rejected</c>) or returned to work (<c>Draft</c>, last journal event is <c>Reopen</c>; a withdrawal by the author does not count),
    /// of documents where <paramref name="userId"/> is the owner or the sheet's last submitter (in projects
    /// <paramref name="ownedProjectIds"/>), or of documents <paramref name="participatedDocumentIds"/>; from the oldest
    /// return, after <paramref name="after"/>, at most <paramref name="take"/>.
    /// </summary>
    /// <remarks>
    /// There is deliberately no separate port: the same "sheet × period" pair from <c>wf.ApprovalState</c>, the same projects
    /// (<see cref="ListProjectsAsync"/> — an archived project is not served again) and the same keyset. Whose task it is and whether
    /// the sheet is visible is decided by the handler (<c>ListMyReturnedSheetsHandler</c>); the store only narrows the candidates.
    /// </remarks>
    /// <param name="userId">Caller (owner = <c>Document.CreatedByUserId</c>, D-443: the owner can be transferred).</param>
    /// <param name="ownedProjectIds">Projects whose documents the caller sees by roles.</param>
    /// <param name="requireIncludedSheet">
    /// The sheet must be part of the document (<c>IsIncluded</c>) — for a reader with restrictions below the project, as in the queue.
    /// </param>
    /// <param name="after">Cursor (exclusive); <c>null</c> = from the start.</param>
    /// <param name="take">Page size.</param>
    /// <param name="participatedDocumentIds">Documents where the caller has an active participant grant.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ReturnedSheetCandidate>> ListReturnedAsync(
        int userId,
        IReadOnlyCollection<int> ownedProjectIds,
        bool requireIncludedSheet,
        ReturnedSheetsCursor? after,
        int take,
        IReadOnlyCollection<long> participatedDocumentIds,
        CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): template version of a document of another (non-primary) project template for the period —
    /// <c>doc.fn_TemplateVersionOf</c>; the queue takes the snapshot and route of this version, not of the primary template's version.
    /// </summary>
    public Task<int?> TemplateVersionOfAsync(int projectId, int templateId, int periodKey, CancellationToken ct)
        => throw new NotSupportedException("Версія пари проєкт × шаблон (B74) не реалізована цим сховищем.");
}

/// <summary>Project for the queue.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Project code.</param>
/// <param name="TemplateVersionId">Project template version.</param>
/// <param name="TemplateCode">Template code.</param>
/// <param name="Status">Project status.</param>
/// <param name="IsArchiving">Archiving in progress.</param>
/// <param name="MultiVersion">RPT-STABLE B2: part of the project's periods is on another template version (version scale).</param>
/// <param name="PrimaryTemplateId">✎ B74 P3 (D-576): primary template of the project (template of <paramref name="TemplateVersionId"/>).</param>
public sealed record ApprovalQueueProject(
    int ProjectId, string ProjectCode, int TemplateVersionId, string TemplateCode, ProjectStatus Status, bool IsArchiving,
    bool MultiVersion = false, int? PrimaryTemplateId = null);

/// <summary>Current routes with steps and role codes.</summary>
/// <param name="Routes">Routes with steps.</param>
/// <param name="RoleCodes">Role code by its identifier (step roles).</param>
public sealed record ApprovalQueueRoutes(
    IReadOnlyList<ApprovalRoute> Routes, IReadOnlyDictionary<int, string> RoleCodes)
{
    /// <summary>✎ B155: template of the version — for the template's routes (only versions referenced by projects and documents).</summary>
    public IReadOnlyDictionary<int, int> VersionTemplates { get; init; } = new Dictionary<int, int>();

    /// <summary>✎ B155: built-in general role <c>Approver</c>; <c>null</c> = absent.</summary>
    public int? GeneralApproverRoleId { get; init; }
}

/// <summary>Submitted "sheet × period" pair of a document.</summary>
/// <param name="StateId">State key (order tie-breaker).</param>
/// <param name="DocumentId">Document.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="DocumentKey">Document business key.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="SubmittedAt">Submission moment (UTC); order and cursor.</param>
/// <param name="SubmittedByUserId">Who submitted.</param>
/// <param name="SubmittedByDisplayName">Name of the submitter; <c>null</c> = no user.</param>
/// <param name="CurrentStepId">Stored route step.</param>
public sealed record ApprovalQueueCandidate(
    long StateId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    int SheetDefId,
    int PeriodKey,
    DateTime SubmittedAt,
    int? SubmittedByUserId,
    string? SubmittedByDisplayName,
    int? CurrentStepId)
{
    /// <summary>Sheet copy (RS); <c>null</c> = original.</summary>
    public long? SheetCopyId { get; init; }

    /// <summary>✎ B74 P3 (D-576): document template (<c>Document.TemplateId</c>); <c>null</c> = the project's primary template.</summary>
    public int? DocumentTemplateId { get; init; }

    /// <summary>
    /// ✎ P-1129-ACCESS (3a): document owner (<c>Document.CreatedByUserId</c>); <c>null</c> = unknown (in owner
    /// mode — closed).
    /// </summary>
    public int? DocumentOwnerUserId { get; init; }

    /// <summary>✎ fx-live-leftovers-2 (AC-3): document name (<c>Document.NameL10n</c>); <c>null</c> = no name.</summary>
    public Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n { get; init; }
}

/// <summary>✎ P-1129-ACCESS (3a): the user's own documents in owner-mode projects (without ViewAll).</summary>
/// <param name="UserId">Owner (<c>Document.CreatedByUserId</c>).</param>
/// <param name="ProjectIds">"Own documents only" projects.</param>
public sealed record OwnedDocumentsScope(int UserId, IReadOnlyCollection<int> ProjectIds);

/// <summary>Position in the queue order: submission moment (UTC ticks) and state key.</summary>
/// <param name="SubmittedAtTicks">Ticks of the submission moment.</param>
/// <param name="StateId">State key.</param>
public sealed record ApprovalQueueCursor(long SubmittedAtTicks, long StateId);

/// <summary>Rejected "sheet × period" pair of a document.</summary>
/// <param name="StateId">State key (order tie-breaker).</param>
/// <param name="DocumentId">Document.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="DocumentKey">Document business key.</param>
/// <param name="DocumentNameL10n">Document name; <c>null</c> = not set.</param>
/// <param name="OwnerUserId">Document owner.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="ReturnedAt">When returned (UTC); order and cursor.</param>
/// <param name="ReturnedByDisplayName">Who returned it; <c>null</c> = no user.</param>
/// <param name="Reason">Reason for the return.</param>
public sealed record ReturnedSheetCandidate(
    long StateId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    LocalizedText? DocumentNameL10n,
    int OwnerUserId,
    int SheetDefId,
    int PeriodKey,
    DateTime ReturnedAt,
    string? ReturnedByDisplayName,
    string Reason)
{
    /// <summary>Last submitter of the sheet for the period (<c>ApprovalState.SubmittedByUserId</c>; set only by submission).</summary>
    public int? SubmittedByUserId { get; init; }

    /// <summary>Who returned it; <c>null</c> = unknown.</summary>
    public int? ReturnedByUserId { get; init; }

    /// <summary>Kind of return.</summary>
    public ReturnKind Kind { get; init; } = ReturnKind.Rejected;

    /// <summary>Sheet copy (RS); <c>null</c> = original.</summary>
    public long? SheetCopyId { get; init; }

    /// <summary>✎ B74 P3 (D-576): document template (<c>Document.TemplateId</c>); <c>null</c> = the project's primary template.</summary>
    public int? DocumentTemplateId { get; init; }
}

/// <summary>✎ D-449: kind of return for rework.</summary>
public enum ReturnKind
{
    /// <summary>Rejection by the approver (<c>Rejected</c>).</summary>
    Rejected = 1,

    /// <summary>Return to work with the <c>Document.Reopen</c> permission (<c>Draft</c>, last event is <c>Reopen</c>).</summary>
    Reopened = 2,
}

/// <summary>Position in the block order: return moment (UTC ticks) and state key.</summary>
/// <param name="ReturnedAtTicks">Ticks of the return moment.</param>
/// <param name="StateId">State key.</param>
public sealed record ReturnedSheetsCursor(long ReturnedAtTicks, long StateId);
