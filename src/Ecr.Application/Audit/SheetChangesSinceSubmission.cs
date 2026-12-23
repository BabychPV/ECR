// src/Ecr.Application/Audit/SheetChangesSinceSubmission.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Audit;

/// <summary>A page of what changed in a sheet since it was submitted.</summary>
/// <param name="SubmittedAt">Moment of the submission; <c>null</c> — the sheet is not submitted, nothing to show.</param>
/// <param name="Token">What the reader has seen; goes back with the approval. <c>null</c> — the sheet is not submitted.</param>
/// <param name="CellCount">Cells whose value differs from the submitted one.</param>
/// <param name="RowsAdded">Rows added.</param>
/// <param name="RowsRemoved">Rows removed.</param>
/// <param name="Items">Removed rows, added rows, then cells; newest first within each.</param>
/// <param name="NextCursor">Cursor of the next page; <c>null</c> — the end.</param>
public sealed record ChangesSinceSubmissionPage(
    DateTime? SubmittedAt, string? Token, int CellCount, int RowsAdded, int RowsRemoved,
    IReadOnlyList<SheetActivityItem> Items, string? NextCursor);

/// <summary>
/// The numbers that changed after the submission, for the person who approves, and the check that the decision belongs to the
/// numbers this person saw (fx-submitted-sheet-source-data).
/// </summary>
/// <remarks>The bounds of reading are those of the journal of the sheet: hidden columns and tables give neither items nor counts.</remarks>
public sealed class SheetChangesSinceSubmission(
    GetDocumentHandler getDocument,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IWorkflowStore workflow,
    ISubmittedSheetChangeStore store,
    IMonthColumnRouter? monthRouter = null,
    IMetadataCache? metadata = null,
    IColumnPathMapper? columnPaths = null,
    IRegistryStore? registries = null,
    IRowStore? rowStore = null)
{
    /// <summary>The right to read the list: the one of reading the document.</summary>
    public const string Permission = ListDocumentsHandler.Permission;

    /// <summary>The refusal «numbers have changed since you opened this».</summary>
    public const string ChangedSinceSeenMessageKey = "err.ECR-DOC-0409.changedSinceSeen";

    private const int CellTag = 0;
    private const int AddedTag = 1;
    private const int RemovedTag = 2;

    /// <summary>A page of the changes.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
    /// <param name="limit">Page size; <c>0</c> — the default one.</param>
    /// <param name="cursor">Cursor.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChangesSinceSubmissionPage> HandleAsync(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, int limit, string? cursor, CancellationToken ct)
    {
        var key = PeriodKey.Parse(periodKey);
        var size = limit == 0 ? GetSheetActivityHandler.DefaultLimit : limit;
        if (size is < 1 or > GetSheetActivityHandler.MaxLimit)
        {
            throw new BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
                $"Page size is outside 1..{GetSheetActivityHandler.MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = GetSheetActivityHandler.MaxLimit.ToString(CultureInfo.InvariantCulture),
                });
        }

        var bounds = await ScopeAsync(documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false);
        var state = (await workflow.GetSheetsAsync(documentId, key, ct).ConfigureAwait(false))
            .FirstOrDefault(s => s.SheetDefId == sheetDefId && s.SheetCopyId == sheetCopyId);
        if (state is not { Status: DocumentStatus.Submitted, SubmittedAt: { } submittedAt })
        {
            return new ChangesSinceSubmissionPage(null, null, 0, 0, 0, [], null);
        }

        // The totals first: what is written between the two reads makes the token older than the list, so the approval asks to look
        // again; the other order would vouch for numbers the list doesn't have.
        var scope = bounds with { SubmittedAt = submittedAt };
        var totals = await store.CountAsync(scope, ct).ConfigureAwait(false);
        var (items, next) = await ReadPageAsync(scope, size, ActivityCursor.Decode(cursor), ct).ConfigureAwait(false);
        return new ChangesSinceSubmissionPage(
            DateTime.SpecifyKind(submittedAt, DateTimeKind.Utc), TokenOf(submittedAt, totals.Records), totals.Cells, totals.RowsAdded,
            totals.RowsRemoved, items, next);
    }

    /// <summary>What the current person may read of the sheet; the moment of the submission is set by the caller.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="key">Period.</param>
    /// <param name="sheetCopyId">Copy of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<SubmittedSheetScope> ScopeAsync(
        long documentId, int sheetDefId, PeriodKey key, long? sheetCopyId, CancellationToken ct)
    {
        var document = await getDocument.HandleAsync(documentId, key.Value, ct).ConfigureAwait(false)
                       ?? throw GetSheetActivityHandler.NotFound(documentId);
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility
            .RequireInDocumentAsync(access, profile, documentId, document.ProjectId, Permission, ct).ConfigureAwait(false);

        var anyPeriod = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriod.InPeriod(key);
        var columns = readable.VisibleColumnIdsOfSheet(sheetDefId);
        if (readable.SheetCodeOf(sheetDefId) is null || columns is null)
        {
            throw GetSheetActivityHandler.NotFound(documentId);
        }

        var owners = await OwnerPeriodColumns
            .CollectAsync(monthRouter, metadata, anyPeriod, documentId, key, columns, ct, sheetDefId: sheetDefId)
            .ConfigureAwait(false);
        (columns, owners) = await GetSheetActivityHandler
            .WithLineageAsync(columnPaths, columns, owners, documentId, ct).ConfigureAwait(false);
        var tables = await GetSheetActivityHandler
            .WithTableLineageAsync(columnPaths, readable.VisibleTableIdsOfSheet(sheetDefId) ?? [], documentId, ct).ConfigureAwait(false);
        return new SubmittedSheetScope(documentId, key.Value, sheetCopyId, default, columns, tables, owners);
    }

    /// <summary>Refuses the approval when something was written after the person had read the list.</summary>
    /// <param name="scope">What the person may read.</param>
    /// <param name="state">State of the sheet, read under its exclusive lock.</param>
    /// <param name="seen">Token of the list on the screen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException">Numbers have changed since.</exception>
    public async Task EnsureSeenAsync(SubmittedSheetScope scope, ApprovalState state, string seen, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(seen);
        if (state.SubmittedAt is not { } submittedAt)
        {
            return;
        }

        var totals = await store.CountAsync(scope with { SubmittedAt = submittedAt }, ct).ConfigureAwait(false);
        var current = TokenOf(submittedAt, totals.Records);
        if (string.Equals(current, seen.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        // A token of another submission (or a broken one) can't be subtracted: everything since this submission is new.
        var prefix = TokenOf(submittedAt, 0)[..^1];
        var known = seen.StartsWith(prefix, StringComparison.Ordinal)
                    && long.TryParse(seen.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n
            : 0;
        throw new ConcurrencyConflictException(
            Domain.Errors.ErrorCodes.DocumentSubmitted,
            "Numbers of the sheet changed after the person who approves had read them; the decision is not recorded.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ChangedSinceSeenMessageKey,
                ["count"] = Math.Max(1, totals.Records - known).ToString(CultureInfo.InvariantCulture),
                ["seenChanges"] = current,
            });
    }

    private static string TokenOf(DateTime submittedAt, long records)
        => string.Create(CultureInfo.InvariantCulture, $"{submittedAt.Ticks:x}-{records}");

    private async Task<(IReadOnlyList<SheetActivityItem> Items, string? Next)> ReadPageAsync(
        SubmittedSheetScope scope, int size, (DateTime At, int Tag, long Id)? after, CancellationToken ct)
    {
        var page = new List<(DateTime At, int Tag, long Id, SheetActivityItem Item)>(size + 1);
        if (after is not { Tag: CellTag })
        {
            var rows = await store
                .ReadRowsAsync(scope, size + 1, after is { } a ? (a.Tag == RemovedTag, a.Id) : null, ct).ConfigureAwait(false);
            var placed = await CellChangeRowPositions
                .WithScreenPositionsAsync(
                    [.. rows.Select(r => (r.Change.TableInstanceId, Item: SheetActivityQuery.ToItem(r.Change) with
                    {
                        RemovedValues = r.Values.Count == 0 ? null : r.Values,
                    }))],
                    rowStore, metadata, ct)
                .ConfigureAwait(false);
            page.AddRange(rows.Select((r, i) => (
                r.Change.ChangedAt, r.Change.Action == RowChangeAction.Deleted ? RemovedTag : AddedTag, r.Change.Id, placed[i])));
        }

        if (page.Count <= size)
        {
            var cells = await store
                .ReadCellsAsync(
                    scope, size + 1 - page.Count, after is { Tag: CellTag } a ? (a.At, a.Id) : null, ct)
                .ConfigureAwait(false);
            cells = await LookupValueLabels.WithLabelsAsync(cells, registries, ct).ConfigureAwait(false);
            cells = await CellChangeRowPositions.WithScreenPositionsAsync(cells, rowStore, metadata, ct).ConfigureAwait(false);
            page.AddRange(cells.Select(c => (c.ChangedAt, CellTag, c.Id, SheetActivityQuery.ToItem(c))));
        }

        if (page.Count <= size)
        {
            return ([.. page.Select(p => p.Item)], null);
        }

        var last = page[size - 1];
        return ([.. page.Take(size).Select(p => p.Item)], ActivityCursor.Encode(last.At, last.Tag, last.Id));
    }
}
