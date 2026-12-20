using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>A document composition row that is a sheet original or its copy.</summary>
/// <param name="Id">Identifier (<c>doc.DocumentSheet.Id</c>) — also the <c>SheetCopyId</c> in the copy's data.</param>
/// <param name="OriginalId">Group original (for an original — itself).</param>
/// <param name="SheetDefId">Template sheet.</param>
/// <param name="Ordinal">Number in the group: 1 — original, 2… — copies.</param>
/// <param name="IsCopy">Whether this is a copy.</param>
public sealed record SheetCopyRef(long Id, long OriginalId, int SheetDefId, short Ordinal, bool IsCopy);

/// <summary>State of a copy in a period that forbids deleting it (<c>Submitted</c>/<c>Approved</c>).</summary>
/// <param name="PeriodKey">Period.</param>
/// <param name="Status">State.</param>
public sealed record SheetCopyWorkflowBlock(int PeriodKey, DocumentStatus Status);

/// <summary>Copy in a group: Id and number.</summary>
/// <param name="SheetCopyId">Copy Id (<c>doc.DocumentSheet.Id</c>).</param>
/// <param name="Ordinal">Number in the group (2…).</param>
public sealed record SheetCopyOrdinal(long SheetCopyId, short Ordinal);

/// <summary>Name and copies of a sheet in the document composition — for displaying "&lt;Name&gt; N" (<c>SheetCopyNaming</c>).</summary>
/// <param name="SheetDefId">Template sheet.</param>
/// <param name="NameOverride">Group name set in the document; <c>null</c> — from the template.</param>
/// <param name="Copies">Copies in ascending number order; empty — no copies.</param>
/// <param name="SheetCode">
/// ✎ B2 L4 (finding 8): sheet code. After the version is moved "from a month", the document composition points to the sheet of the CURRENT version, while
/// the period before X shows the sheets of the OLD one — the Ids differ, the code is the same: the period's group is looked up by code. <c>null</c> — the code
/// store does not provide it (hand-written wrappers in tests): by Id only.
/// </param>
public sealed record SheetCopyGroupInfo(
    int SheetDefId, LocalizedText? NameOverride, IReadOnlyList<SheetCopyOrdinal> Copies, string? SheetCode = null);

/// <summary>Sheet group in a document: the original and its copies.</summary>
/// <param name="OriginalId">Original.</param>
/// <param name="SheetDefId">Template sheet that is in the document composition (Id of the composition row, not necessarily the one requested).</param>
/// <param name="NameOverride">Group name set in the document.</param>
/// <param name="CopyCount">How many copies.</param>
public sealed record SheetCopyGroup(long OriginalId, int SheetDefId, LocalizedText? NameOverride, int CopyCount);

/// <summary>Document sheet copies: the composition (<c>doc.DocumentSheet</c>) and its consequences in the data.</summary>
/// <remarks>
/// ⛔ All methods — only INSIDE a transaction in which the caller already holds the EXCLUSIVE lock on the document structure
/// (<see cref="ISheetEditGate.EnterStructureAsync"/>): it excludes concurrent edits, submissions and import, so
/// "check — change" is atomic and two simultaneous operations on a group do not mix.
/// </remarks>
public interface IDocumentSheetCopyStore
{
    /// <summary>
    /// Group names and copies of all document sheets — a read for display (Excel, API). Does not require the structure lock.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Only groups with a name in the document or with copies; the rest are shown per the template.</returns>
    public Task<IReadOnlyList<SheetCopyGroupInfo>> ListGroupsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, batch): <see cref="ListGroupsAsync"/> for many documents in one call.
    /// The key is present for every requested document.
    /// </summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Groups per document — the same as one by one.</returns>
    /// <remarks>The default implementation goes one by one (test stubs); the real one — <c>DocumentSheetCopyStore</c>, a single query.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<SheetCopyGroupInfo>>> ListGroupsOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var groups = new Dictionary<long, IReadOnlyList<SheetCopyGroupInfo>>();
        foreach (var documentId in documentIds.Distinct())
        {
            groups[documentId] = await ListGroupsAsync(documentId, ct).ConfigureAwait(false);
        }

        return groups;
    }

    /// <summary>
    /// TC02: how many live (not deleted) chat messages are in each document copy (per chat summaries, all tables of the
    /// copy); copies without a chat are absent. A read for display, no lock needed.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<long, int>> ChatMessageCountsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Sheet group in the document composition; <c>null</c> — the sheet is not in the composition.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">
    /// Sheet — an Id from the version of any document period: not in the composition by Id — a composition sheet with the same CODE is looked up
    /// (✎ B2 L4, finding 8; precedent — <c>IDocumentStore.HasSheetAsync</c>).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <see cref="SheetCopyGroup.SheetDefId"/> of the result — the Id of the sheet of the COMPOSITION ITSELF (may differ from the requested one):
    /// it is used to call the remaining store methods and the snapshot of the current version.
    /// </remarks>
    public Task<SheetCopyGroup?> FindGroupAsync(long documentId, int sheetDefId, CancellationToken ct);

    /// <summary>Document composition row by Id (original or copy); <c>null</c> — does not belong to the document.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetCopyId">Composition row.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SheetCopyRef?> FindAsync(long documentId, long sheetCopyId, CancellationToken ct);

    /// <summary>Adds an empty copy of the original with the next group number.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Copy Id and its number. Table instances in periods are created lazily by <c>RowStore</c>.</returns>
    public Task<(long SheetCopyId, short Ordinal)> AddCopyAsync(long documentId, int sheetDefId, CancellationToken ct);

    /// <summary>Sets the group name on the original.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="name">New name.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task RenameGroupAsync(long documentId, int sheetDefId, LocalizedText name, CancellationToken ct);

    /// <summary>
    /// First (by period) <c>Submitted</c>/<c>Approved</c> state of the copy, read UNDER the lock; <c>null</c> — none.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetCopyId">Copy.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<SheetCopyWorkflowBlock?> FindBlockingStateAsync(long documentId, long sheetCopyId, CancellationToken ct);

    /// <summary>
    /// Deletes a copy: instances, rows and cells in every period, states and event log, the composition row itself — and
    /// renumbers the remaining copies of the group (3→2). Submission snapshots (<c>calc.SubmissionSnapshot</c>) remain.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetCopyId">Copy.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many cells were deleted.</returns>
    public Task<int> DeleteCopyAsync(long documentId, long sheetCopyId, CancellationToken ct);

    /// <summary>
    /// TC02: deletes the copy's chat (mentions, "read" marks, messages, summaries of all its tables) in the caller's
    /// transaction; the security log, where the texts of the deleted messages already lie, remains.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetCopyId">Copy.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many live messages were deleted together with the chat.</returns>
    public Task<int> DeleteChatAsync(long documentId, long sheetCopyId, CancellationToken ct);

    /// <summary>
    /// SHEETNAME(): document periods that already have instances of these tables (original or copy) — only these are worth
    /// recalculating after a group name change; the other periods get the value on first open.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefIds">Sheet tables.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Period keys; <c>null</c> — the store cannot answer (hand-written wrappers in tests): no narrowing.</returns>
    public Task<IReadOnlySet<int>?> PeriodsWithInstancesAsync(
        long documentId, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>?>(null);
}
