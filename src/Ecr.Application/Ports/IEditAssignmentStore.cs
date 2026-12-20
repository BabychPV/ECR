// src/Ecr.Application/Ports/IEditAssignmentStore.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Assignee's handover to the user in "My tasks" (<c>GET /me/edit-assignments</c>): only THEIR row,
/// without the names of other assignees (R9).
/// </summary>
/// <param name="AssignmentId">Handover.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="Slice">Handover slice.</param>
/// <param name="Status">User's state as an assignee.</param>
/// <param name="ReturnReason">Return reason (only for <c>Returned</c>).</param>
/// <param name="Note">Owner's instruction.</param>
/// <param name="DelegatedByUserId">Who handed over.</param>
/// <param name="ExpiresAt">Validity deadline (UTC).</param>
/// <param name="StatusChangedAt">When the state last changed (UTC).</param>
public sealed record EditAssignmentTaskRow(
    long AssignmentId,
    long DocumentId,
    EditAssignmentSlice Slice,
    EditAssignmentRecipientStatus Status,
    string? ReturnReason,
    string? Note,
    int DelegatedByUserId,
    DateTime? ExpiresAt,
    DateTime StatusChangedAt);

/// <summary>Document handover facts for re-checking a write under a lock (EA-B).</summary>
/// <param name="OwnerUserId">Document author.</param>
/// <param name="Facts">Document handovers from the user's point of view.</param>
public sealed record EditAssignmentGateFacts(
    int OwnerUserId, IReadOnlyList<Ecr.Application.Security.EditAssignmentFact> Facts);

/// <summary>
/// Slice handover store (EA-1, <c>doc.EditAssignment*</c>). All methods — inside
/// <see cref="IUnitOfWork.ExecuteInTransactionAsync"/> where they write; saving — via
/// <see cref="IUnitOfWork.SaveChangesAsync"/>.
/// </summary>
/// <remarks>
/// ⛔ Selecting a specific handover is always by the PAIR <c>(DocumentId, Id)</c> (T7, IDOR): someone else's handover
/// or a handover of another document gives <c>null</c>, not 403 (a single "not found" answer).
/// </remarks>
public interface IEditAssignmentStore
{
    /// <summary>All document handovers with assignees (tracked).</summary>
    public Task<IReadOnlyList<EditAssignment>> ListByDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>Handover by the pair <c>(documentId, assignmentId)</c> with assignees (tracked); none — <c>null</c>.</summary>
    public Task<EditAssignment?> FindAsync(long documentId, long assignmentId, CancellationToken ct);

    /// <summary>
    /// The same, but the handover row is taken under <c>UPDLOCK, ROWLOCK</c>: for state transitions and the re-check
    /// under the sheet gate (EA-2). Called INSIDE a transaction.
    /// </summary>
    public Task<EditAssignment?> FindForUpdateAsync(long documentId, long assignmentId, CancellationToken ct);

    /// <summary>Handover by the canonical slice key (upsert is idempotent); none — <c>null</c>.</summary>
    public Task<EditAssignment?> FindBySliceKeyAsync(long documentId, string sliceKey, CancellationToken ct);

    /// <summary>How many handovers the document has (limit <see cref="EditAssignment.MaxPerDocument"/>).</summary>
    public Task<int> CountByDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Document handover facts for the user THEMSELVES under shared <c>REPEATABLEREAD, ROWLOCK</c> (EA-B): re-check
    /// of the handover in the write transaction, under the sheet lock. State transitions wait for
    /// this transaction to finish; withdrawals/"Filled" committed earlier are visible here.
    /// Called INSIDE a transaction.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="userId">Who writes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Document author and facts; an empty list — no handovers.</returns>
    public Task<EditAssignmentGateFacts> ReadFactsForGateAsync(long documentId, int userId, CancellationToken ct);

    /// <summary>Adds a new handover to the context (the write is <see cref="IUnitOfWork.SaveChangesAsync"/>).</summary>
    public void Add(EditAssignment assignment);

    /// <summary>Deletes a handover together with assignees (withdrawing the handover).</summary>
    public void Remove(EditAssignment assignment);

    /// <summary>
    /// "My tasks": the user's handovers as an assignee in the given states. Only their rows; handovers
    /// of documents the user does not see are filtered out by the caller (<c>SeesDocumentsOf</c>).
    /// </summary>
    /// <param name="userId">Assignee.</param>
    /// <param name="statuses">Required states.</param>
    /// <param name="documentId">Narrow to a document; <c>null</c> — all.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<EditAssignmentTaskRow>> ListTasksAsync(
        int userId,
        IReadOnlyCollection<EditAssignmentRecipientStatus> statuses,
        long? documentId,
        CancellationToken ct);
}

/// <summary>Store of owner assignee sets (EA-1, <c>doc.EditorSet*</c>).</summary>
/// <remarks>⛔ Selection is always by the pair <c>(OwnerUserId, Id)</c>: someone else's set — <c>null</c> (T7).</remarks>
public interface IEditorSetStore
{
    /// <summary>Owner sets with members (tracked), by name.</summary>
    public Task<IReadOnlyList<EditorSet>> ListByOwnerAsync(int ownerUserId, CancellationToken ct);

    /// <summary>Set by the pair <c>(ownerUserId, setId)</c> with members; someone else's or missing — <c>null</c>.</summary>
    public Task<EditorSet?> FindAsync(int ownerUserId, int setId, CancellationToken ct);

    /// <summary>How many sets the owner has (limit <see cref="EditorSet.MaxPerOwner"/>).</summary>
    public Task<int> CountByOwnerAsync(int ownerUserId, CancellationToken ct);

    /// <summary>Whether the owner has a set with this name (case-insensitive — by the database collation).</summary>
    public Task<bool> NameExistsAsync(int ownerUserId, string name, int? exceptSetId, CancellationToken ct);

    /// <summary>Adds a set to the context.</summary>
    public void Add(EditorSet set);

    /// <summary>
    /// Deletes a set with members and nulls <c>AppliedSetId</c> in the handovers that referred to it
    /// (<c>ON DELETE SET NULL</c> is disabled by the database convention).
    /// </summary>
    public Task RemoveAsync(EditorSet set, CancellationToken ct);
}
