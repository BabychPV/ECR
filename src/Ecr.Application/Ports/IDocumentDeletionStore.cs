using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>Deleting a draft document (right <c>Document.Delete</c>).</summary>
/// <remarks>
/// A separate port, not two methods in <see cref="IDocumentStore"/>: that one has about a dozen
/// test fakes, and each would have to implement a deletion it does not touch.
/// All methods are called inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.
/// </remarks>
public interface IDocumentDeletionStore
{
    /// <summary>
    /// Reads the document's sheet states under a range lock until the end of the transaction,
    /// so that a parallel submission cannot slip in between the "draft" check and the deletion.
    /// </summary>
    public Task<DocumentWorkflowFacts> LockWorkflowFactsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Project state of the document and periods in which the document has data (cells or PI values beyond
    /// the row window) — periods under <c>UPDLOCK</c> until the end of the transaction.
    /// </summary>
    /// <remarks>
    /// ⛔ R9-F3 / F3-01: deletion erases data across ALL periods of the document, so "a closed period
    /// blocks everyone" (02c A7) and the project archive apply here too. The lock is the same <c>UPDLOCK</c>
    /// that <c>ClosedPeriodGuard</c> takes: a parallel period closing does not slip between
    /// the check and the deletion. Called BEFORE <see cref="LockWorkflowFactsAsync"/> — the order
    /// "period → sheet state", as in <c>Recall</c>/<c>Reopen</c>.
    /// </remarks>
    public Task<DocumentFreezeFacts> LockFreezeFactsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, AC-5): the same for owner mode — the period's "data" is only HUMAN (the <c>aud</c> ∪ <c>arc</c>
    /// edit log, including what was carried over by migration); recalculation and collection are reproducible and do not block deletion.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token (of the transaction).</param>
    public Task<DocumentFreezeFacts> LockHumanFreezeFactsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, R1): human edits of the document made by someone OTHER than <paramref name="exceptUserId"/> — whose data will be lost
    /// (person × sheet × table × period), across all periods.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="exceptUserId">Who is deleting (their own edits are not counted).</param>
    /// <param name="ct">Cancellation token (of the transaction).</param>
    public Task<DocumentLostData> FindLostDataAsync(long documentId, int exceptUserId, CancellationToken ct);

    /// <summary>Deletes the document and all its working data.</summary>
    /// <returns>How many cells were deleted — for the trace in the security log.</returns>
    public Task<int> DeleteAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ PSS-15 (review L-new-1, D-562): if the document is the SOURCE of a direct reference (✎ P4: the <c>DOCVALUE</c> source template; the
    /// <c>cfg.DocumentSourceBinding</c> link was removed), touches the consumer documents (<c>doc.Document.ModifiedAt</c>): after the source is deleted
    /// the nightly recalculation would otherwise not see the change of the consumer's input (the source document no longer exists to look for changes in).
    /// </summary>
    /// <param name="documentId">Document being deleted (called BEFORE <see cref="DeleteAsync"/>: the template — by instances).</param>
    /// <param name="userId">Who is deleting.</param>
    /// <param name="utcNow">Moment.</param>
    /// <param name="ct">Cancellation token (of the transaction).</param>
    /// <returns>How many consumers were marked; 0 — the document is not a source.</returns>
    public Task<int> TouchSourceConsumersAsync(long documentId, int userId, DateTime utcNow, CancellationToken ct);
}

/// <summary>✎ 3c (R1): other people's data that will disappear with the document.</summary>
/// <param name="TotalEdits">How many edits in total.</param>
/// <param name="Rows">Rows (no more than <see cref="MaxRows"/>).</param>
/// <param name="Truncated">There are more rows than were returned.</param>
public sealed record DocumentLostData(long TotalEdits, IReadOnlyList<DocumentLostDataRow> Rows, bool Truncated)
{
    /// <summary>Row ceiling in the refusal.</summary>
    public const int MaxRows = 50;

    /// <summary>No one else's data.</summary>
    public static readonly DocumentLostData None = new(0, [], false);
}

/// <summary>Edits of one person in a table for a period.</summary>
/// <param name="UserId">Who made them.</param>
/// <param name="DisplayName">Name; <c>null</c> — the user does not exist.</param>
/// <param name="SheetCode">Sheet; <c>null</c> — the table row no longer exists.</param>
/// <param name="TableCode">Table; <c>null</c> — the table row no longer exists.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Edits">How many edits.</param>
public sealed record DocumentLostDataRow(
    int UserId, string? DisplayName, string? SheetCode, string? TableCode, int PeriodKey, long Edits);

/// <summary>Everything from which the domain decides whether the document is a draft.</summary>
/// <param name="SheetStates">Sheet × period states.</param>
/// <param name="HasWorkflowHistory">There are approval events or submission snapshots.</param>
public sealed record DocumentWorkflowFacts(
    IReadOnlyCollection<ApprovalState> SheetStates, bool HasWorkflowHistory);

/// <summary>Everything from which the handler decides whether the document's data is not yet frozen.</summary>
/// <param name="ProjectStatus">State of the document's project.</param>
/// <param name="IsArchiving">Whether the project archiving is in progress.</param>
/// <param name="PeriodsWithData">Project periods in which the document has data.</param>
public sealed record DocumentFreezeFacts(
    ProjectStatus ProjectStatus, bool IsArchiving, IReadOnlyList<Period> PeriodsWithData);
