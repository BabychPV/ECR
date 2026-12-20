// src/Ecr.Application/Ports/IEditAssignmentStore.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Assignee's handover to the user in "My tasks" (<c>GET /me/edit-assignments</c>): only THEIR row,
/// without the names of other assignees (R9).
/// </summary>
/// <param name="AssignmentId">Передача.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="Slice">Зріз передачі.</param>
/// <param name="Status">Стан користувача як виконавця.</param>
/// <param name="ReturnReason">Причина повернення (лише для <c>Returned</c>).</param>
/// <param name="Note">Інструкція власника.</param>
/// <param name="DelegatedByUserId">Хто передав.</param>
/// <param name="ExpiresAt">Термін дії (UTC).</param>
/// <param name="StatusChangedAt">Коли стан змінювався востаннє (UTC).</param>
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

/// <summary>Факти передач документа для повторної перевірки запису під блокуванням (EA-B).</summary>
/// <param name="OwnerUserId">Автор документа.</param>
/// <param name="Facts">Передачі документа з погляду користувача.</param>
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
    /// <param name="documentId">Документ.</param>
    /// <param name="userId">Хто пише.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Автор документа й факти; порожній список — передач немає.</returns>
    public Task<EditAssignmentGateFacts> ReadFactsForGateAsync(long documentId, int userId, CancellationToken ct);

    /// <summary>Adds a new handover to the context (the write is <see cref="IUnitOfWork.SaveChangesAsync"/>).</summary>
    public void Add(EditAssignment assignment);

    /// <summary>Deletes a handover together with assignees (withdrawing the handover).</summary>
    public void Remove(EditAssignment assignment);

    /// <summary>
    /// «Мої задачі»: передачі користувача як виконавця у вказаних станах. Лише його рядки; передачі
    /// документів, які користувач не бачить, відсіює викликач (<c>SeesDocumentsOf</c>).
    /// </summary>
    /// <param name="userId">Виконавець.</param>
    /// <param name="statuses">Потрібні стани.</param>
    /// <param name="documentId">Звузити до документа; <c>null</c> — усі.</param>
    /// <param name="ct">Токен скасування.</param>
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
