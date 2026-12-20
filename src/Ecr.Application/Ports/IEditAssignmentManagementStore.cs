// src/Ecr.Application/Ports/IEditAssignmentManagementStore.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Store for managing month handovers (EA-C): reading and changing <c>doc.EditAssignment</c> with
/// a row lock for state transitions.
/// </summary>
/// <remarks>
/// ⚠ NOT what the cell-write decision reads (<c>AccessDecisionService</c>, EA-2): this is a port
/// HUMAN actions (hand over, fill, validate, return, withdraw).
/// ⛔ All "ForUpdate" methods — only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>:
/// the <c>UPDLOCK</c> lock is held until commit, and it is what makes "checked the state — changed it"
/// atomic (and serializes "Filled" with the re-check of the write under the gate, EA-2).
/// </remarks>
public interface IEditAssignmentManagementStore
{
    /// <summary>Document as a reference for authorization; <c>null</c> — no such document.</summary>
    public Task<EditAssignmentDocumentRef?> FindDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// D-443: document row (tracked) under <c>UPDLOCK, ROWLOCK</c> — for the owner handover. Called
    /// INSIDE a transaction; none — <c>null</c>.
    /// </summary>
    public Task<Document?> FindDocumentForOwnerChangeAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ BL-3: how many document sheets (for any period, copies included) are currently SUBMITTED (<c>Submitted</c>). Called
    /// INSIDE the owner handover transaction: document states are read under <c>UPDLOCK, HOLDLOCK</c> until commit, so a
    /// submission that arrives simultaneously with the handover will wait for its commit and will not slip between the check and the owner change.
    /// </summary>
    public Task<int> CountSubmittedSheetsForOwnerChangeAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Locks the document row (<c>UPDLOCK</c>) until the transaction commits; <c>false</c> — the document no longer exists.
    /// Creating/changing a handover goes under this lock: document deletion (which takes the same one)
    /// cannot slip between the check and the insert (audit P2).
    /// </summary>
    public Task<bool> LockDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Locks the handover assignee rows (<c>UPDLOCK</c>) until commit. Called right after taking the handover
    /// row: lock order structure → header → sheet-edit → assignment → recipients (EA-B).
    /// </summary>
    public Task LockRecipientsAsync(long assignmentId, CancellationToken ct);

    /// <summary>
    /// Limits waiting for locks in the current transaction (<c>SET LOCK_TIMEOUT</c>): an exhausted wait is
    /// translated by <c>UnitOfWork</c> into <c>409 ECR-DOC-4091</c> instead of hanging until <c>CommandTimeout</c>.
    /// </summary>
    public Task LimitLockWaitAsync(CancellationToken ct);

    /// <summary>Whether there is a handover of this slice (read without a lock).</summary>
    public Task<bool> SliceExistsAsync(long documentId, string sliceKey, CancellationToken ct);

    /// <summary>Document handover by slice key — with a lock, tracked; <c>null</c> if none.</summary>
    public Task<EditAssignment?> FindBySliceKeyForUpdateAsync(long documentId, string sliceKey, CancellationToken ct);

    /// <summary>Users by identifiers (not deleted and disabled); those absent are not returned in the result.</summary>
    public Task<IReadOnlyDictionary<int, EditAssignmentUserRef>> GetUsersAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>Search of active users by part of name/login; without email and SID.</summary>
    public Task<IReadOnlyList<EditAssignmentUserRef>> SearchCandidatesAsync(string query, int skip, int take, CancellationToken ct);

    /// <summary>
    /// Handovers related to a user: as an assignee (assignee rows) and as an owner
    /// (delegator or document author). Only rows that concern the user themselves.
    /// </summary>
    public Task<IReadOnlyList<MyEditAssignmentRow>> ListMineAsync(
        int userId, long? documentId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (AC-12): the same plus handovers that are AWAITING approval (all assignees have sent), in projects
    /// <paramref name="reviewedProjectIds"/> — for the approval superuser; rows with <c>IsOwnerOf = false</c>.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <param name="documentId">Document; <c>null</c> — all.</param>
    /// <param name="reviewedProjectIds">Owner-mode projects where the user approves anything.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<MyEditAssignmentRow>> ListMineAsync(
        int userId, long? documentId, IReadOnlyCollection<int> reviewedProjectIds, CancellationToken ct)
        => ListMineAsync(userId, documentId, ct);
}

/// <summary>Document for checking handover management rights.</summary>
/// <param name="Id">Document.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="BusinessKey">Business key (for emails and "My tasks").</param>
/// <param name="CreatedByUserId">Document author ("owner").</param>
/// <param name="ProjectStatus">Project state (archive — read only).</param>
/// <param name="IsArchiving">The project is being archived.</param>
public sealed record EditAssignmentDocumentRef(
    long Id, int ProjectId, string BusinessKey, int CreatedByUserId, ProjectStatus ProjectStatus, bool IsArchiving);

/// <summary>User for display in a handover (without SID and without authentication data).</summary>
/// <param name="Id">Identifier.</param>
/// <param name="DisplayName">Display name.</param>
/// <param name="Email">Address for the email; may be missing.</param>
/// <param name="IsActive">Not disabled.</param>
/// <param name="IsWindowsAccount">
/// Domain (AD) account: its groups from the session token are unknown, so "does not see the document" by a profile without
/// groups for it is only "unknown" (P-02).
/// </param>
public sealed record EditAssignmentUserRef(
    int Id, string DisplayName, string? Email, bool IsActive, bool IsWindowsAccount = false);

/// <summary>"My tasks" row: a handover from the user's position.</summary>
/// <param name="AssignmentId">Handover.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="ProjectId">Project (for the visibility check).</param>
/// <param name="DocumentKey">Document business key.</param>
/// <param name="SheetCode">Sheet code of the slice.</param>
/// <param name="TableCode">Table code of the slice.</param>
/// <param name="MonthNumber">Month of the slice.</param>
/// <param name="PeriodKey">Period of the slice.</param>
/// <param name="IsExclusive">Exclusive.</param>
/// <param name="Note">Instruction to the assignees.</param>
/// <param name="DelegatedByUserId">Who handed over.</param>
/// <param name="DelegatedByDisplayName">Name of whoever handed over.</param>
/// <param name="ValidationStatus">Validation of the slice.</param>
/// <param name="MyStatus">The user's own state as an assignee; <c>null</c> — not an assignee.</param>
/// <param name="MyReturnReason">Return reason (for themselves only).</param>
/// <param name="MyStatusChangedAt">When the own state changed.</param>
/// <param name="IsOwnerOf">The user is the delegator or the document author.</param>
/// <param name="RecipientCount">Number of assignees (without names).</param>
/// <param name="FilledCount">How many assignees filled it.</param>
/// <param name="Version">Handover version (for <c>baseVersion</c>).</param>
/// <param name="Level">Participant level (D-443): "to fill for me" and "awaiting validation" — only <c>Write</c>.</param>
public sealed record MyEditAssignmentRow(
    long AssignmentId,
    long DocumentId,
    int ProjectId,
    string DocumentKey,
    string? SheetCode,
    string? TableCode,
    byte? MonthNumber,
    int? PeriodKey,
    bool IsExclusive,
    string? Note,
    int DelegatedByUserId,
    string DelegatedByDisplayName,
    EditAssignmentValidationStatus ValidationStatus,
    EditAssignmentRecipientStatus? MyStatus,
    string? MyReturnReason,
    DateTime? MyStatusChangedAt,
    bool IsOwnerOf,
    int RecipientCount,
    int FilledCount,
    byte[] Version,
    GrantLevel Level = GrantLevel.Write)
{
    /// <summary>
    /// ✎ P-1129-ACCESS (3a): document owner (<c>Document.CreatedByUserId</c>) — row visibility in owner mode;
    /// <c>null</c> — unknown (in owner mode — closed).
    /// </summary>
    public int? DocumentOwnerUserId { get; init; }

    /// <summary>✎ P-1129-ACCESS (AC-12): handover validity period (UTC); <c>null</c> — indefinite.</summary>
    public DateTime? ExpiresAt { get; init; }
}
