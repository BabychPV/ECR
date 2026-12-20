using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Audit writes. Batched **on purpose**: a separate <c>INSERT</c> per cell
/// does not fit the range save budget (300 ms per 100 cells).
/// </summary>
/// <remarks>
/// ⛔ C4. Two kinds of events, and the difference between them is not style but the truth of the journal:
/// <list type="bullet">
/// <item><b>Result</b> event ("role renamed", "version
/// published") describes a change and must live EXACTLY as long as it does:
/// all methods except <see cref="WriteIndependentSecurityEventAsync"/>
/// join the current transaction. So the caller writes the event and saves
/// the change inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>:
/// outside a transaction the <c>INSERT</c> autocommits at once, and rolling back the change leaves
/// in the journal an event that did not happen (while an audit write AFTER the commit leaves a change without
/// a trace if the audit fails).</item>
/// <item><b>Attempt</b> (data access, access denial) is a fact regardless
/// of how the request ended: only
/// <see cref="WriteIndependentSecurityEventAsync"/>.</item>
/// </list>
/// </remarks>
public interface IAuditWriter
{
    /// <summary>Writes cell changes in one operation, in the same transaction.</summary>
    public Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct);

    /// <summary>Writes a structural change.</summary>
    public Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct);

    /// <summary>
    /// Writes a group of structural changes — one record per change, like <see cref="WriteStructureChangeAsync"/>, but with the
    /// minimum of server round trips. By default — one by one; the store overrides it with a batch <c>INSERT</c>.
    /// </summary>
    public async Task WriteStructureChangesAsync(IReadOnlyList<StructureChangeRecord> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        foreach (var change in changes)
        {
            await WriteStructureChangeAsync(change, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes a security event.</summary>
    public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct);

    /// <summary>
    /// Writes a group of security events with the minimum of server round trips, in the same
    /// transaction. For a single event <see cref="WriteSecurityEventAsync"/> remains
    /// — this method does not replace it but is added alongside for callers that
    /// already collect a list (for example the per-row trace of a registry CSV import).
    /// </summary>
    public Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct);

    /// <summary>
    /// Writes a security ATTEMPT event that stays in the journal even when
    /// the surrounding transaction is rolled back (C4).
    /// </summary>
    /// <remarks>
    /// ⚠ Not for result events: a change event written this way survives
    /// the rollback of the change itself — exactly the defect this method is separated from.
    /// </remarks>
    public Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct);

    /// <summary>Writes a publication event with a diff of <b>results</b>, not of code (FR-9.6).</summary>
    public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct);
}

/// <summary>Cell change for audit.</summary>
/// <param name="ChangedAt">Moment of the change in UTC — the audit partition key.</param>
/// <param name="Address">Cell address.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="RowKey">Row key — so the audit can be read without a join.</param>
/// <param name="OldValue">Old value as text.</param>
/// <param name="NewValue">New value.</param>
/// <param name="ChangedByUserId">Author (<b>not SID</b>, R-A2).</param>
/// <param name="Origin">UserEdit | Import | Recalculation | Migration.</param>
/// <param name="IsLateEdit">Change in <c>Grace</c> or after <c>Reopen</c> (D-70).</param>
/// <param name="CorrelationId">End-to-end request identifier.</param>
/// <param name="IsOutOfWindow">
/// The edit is allowed by the <c>Warn</c> policy ("allow with a mark") outside the period's access
/// window (<c>FR-2.16</c>, <c>D-239</c>). Do not confuse with
/// <paramref name="IsLateEdit"/>.
/// </param>
/// <param name="IsOverwrite">
/// ✎ D-447: the edit deliberately overwrote a row changed by someone else after the workbook export
/// (AN-114/D-338, <c>overwrittenRowKeys</c>). Separate from <paramref name="Origin"/>: on a submitted
/// approver sheet <c>Origin = ApproverEdit</c>, and without this flag the overwrite mark would be lost.
/// </param>
/// <param name="Reason">
/// ✎ D-461: reason for a manual value instead of a formula (<c>Origin = FormulaOverride</c>, <c>aud.CellChange.Reason</c>);
/// <c>null</c> for other origins.
/// </param>
public sealed record CellChangeRecord(
    DateTime ChangedAt,
    CellAddress Address,
    long DocumentId,
    string RowKey,
    string? OldValue,
    string? NewValue,
    int ChangedByUserId,
    string Origin,
    bool IsLateEdit,
    string? CorrelationId,
    bool IsOutOfWindow = false,
    bool IsOverwrite = false,
    string? Reason = null);

/// <summary>Structural metadata change.</summary>
public sealed record StructureChangeRecord(
    DateTime ChangedAt, int TemplateVersionId, string EntityType, int EntityId,
    Domain.Enums.ChangeClass ChangeClass, string Operation,
    string? OldJson, string? NewJson, string? ChangeReason, int ChangedByUserId, string? CorrelationId);

/// <summary>Security event.</summary>
public sealed record SecurityEventRecord(
    DateTime ChangedAt, string EventType, int? TargetUserId, int? TargetRoleId,
    string? DetailsJson, int ChangedByUserId, string? CorrelationId);

/// <summary>Publication of a template or methodology version.</summary>
public sealed record PublicationEventRecord(
    DateTime ChangedAt, string EntityType, int EntityId,
    string? ResultDiffJson, string ChangeReason, int ChangedByUserId);
