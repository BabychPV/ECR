// src/Ecr.Application/Audit/SheetChangesSinceSubmission.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Audit;

/// <summary>A page of what changed in a sheet since it was submitted.</summary>
/// <param name="SubmittedAt">Moment of the submission; <c>null</c> — the sheet is not submitted, nothing to show.</param>
/// <param name="Token">What the reader has seen; goes back with the approval. Only on the first page of a submitted sheet.</param>
/// <param name="Totals">How much changed; only on the first page of a submitted sheet.</param>
/// <param name="Items">Cells, the submitted value against the present one; newest first.</param>
/// <param name="NextCursor">Cursor of the next page; <c>null</c> — the end.</param>
/// <param name="OutOfDate">
/// The numbers don't hold their inputs any more, and why; <c>null</c> - they do. Only on the first page of a submitted sheet.
/// </param>
/// <param name="MayMissEntries">Some entries may be missing: the moves of the project leave it open to which column they belong.</param>
public sealed record ChangesSinceSubmissionPage(
    DateTime? SubmittedAt, string? Token, ChangesSinceSubmissionTotals? Totals, IReadOnlyList<SheetActivityItem> Items, string? NextCursor,
    Workflow.OutOfDateFacts? OutOfDate = null, bool MayMissEntries = false);

/// <summary>How much changed in a sheet since it was submitted.</summary>
/// <param name="Cells">Cells whose value differs from the submitted one.</param>
/// <param name="MoreCells">Only the newest changes have been counted: there may be more cells than <paramref name="Cells"/>.</param>
/// <param name="ResultChanges">Changes of results of methodologies; they are not in the list, only counted.</param>
/// <param name="RowsWaitToAdd">New rows of the source; they are added when the sheet is returned to work.</param>
/// <param name="RowsWaitToRemove">Rows the source has no more; they are removed when the sheet is returned to work.</param>
public sealed record ChangesSinceSubmissionTotals(
    int Cells, bool MoreCells, int ResultChanges, int RowsWaitToAdd, int RowsWaitToRemove);

/// <summary>Records of a sheet counted before its lock, and the state of the journal they belong to.</summary>
/// <param name="SubmittedTicks">The submission.</param>
/// <param name="DocumentRecords">Records of the document in the months of the sheet when they were counted.</param>
/// <param name="SheetRecords">Records of the sheet.</param>
/// <param name="TableRowRecords">Records of rows for the tables of the sheet, with its other copies, when they were counted.</param>
/// <param name="RowRecords">Records of rows of the sheet.</param>
public sealed record SheetRecordsAhead(
    long SubmittedTicks, long DocumentRecords, long SheetRecords, long TableRowRecords, long RowRecords);

/// <summary>
/// The numbers that changed after the submission, for the person who approves, and the check that the decision belongs to the
/// numbers this person saw (fx-submitted-sheet-source-data).
/// </summary>
/// <remarks>The bounds of reading are those of the journal of the sheet: hidden columns and tables give neither items nor counts.</remarks>
public sealed class SheetChangesSinceSubmission(
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IWorkflowStore workflow,
    ISubmittedSheetChangeStore store,
    IMonthColumnRouter? monthRouter = null,
    IMetadataCache? metadata = null,
    IColumnPathMapper? columnPaths = null,
    IRegistryStore? registries = null,
    IRowStore? rowStore = null,
    Workflow.OutOfDateApproval? outOfDate = null)
{
    /// <summary>The right to read the list: the one of reading the document.</summary>
    public const string Permission = ListDocumentsHandler.Permission;

    /// <summary>The refusal «numbers have changed since you opened this».</summary>
    public const string ChangedSinceSeenMessageKey = "err.ECR-DOC-0409.changedSinceSeen";

    /// <summary>
    /// How many records of the journal one page looks at. Measured at 100,000 records after the submission: with 500 the first
    /// page costs 10,000 to 14,000 pages of the server, a later one about 7,000, or 15,000 when all its cells came back to the
    /// submitted value. The price grows with this number. Fewer changes than this are counted exactly; the rest is behind
    /// «load more», and the count says «at least».
    /// </summary>
    public const int RecordsPerPage = 500;

    private const int CellTag = 0;

    /// <summary>How often the records are counted before the lock, when the document is being written into.</summary>
    private const int CountsAhead = 3;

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
            return new ChangesSinceSubmissionPage(null, null, null, [], null);
        }

        var scope = bounds with { SubmittedAt = submittedAt };
        var at = DateTime.SpecifyKind(submittedAt, DateTimeKind.Utc);
        if (ActivityCursor.Decode(cursor) is { } after)
        {
            var more = await ReadPageAsync(scope, size, new JournalPosition(after.At, after.Id), ct).ConfigureAwait(false);
            return new ChangesSinceSubmissionPage(at, null, null, more.Items, more.Next, MayMissEntries: scope.MayMissEntries);
        }

        // The token first: what is written between the reads makes it older than the list, so the approval asks to look again; the
        // other order would vouch for numbers the list doesn't have.
        var (seen, mark) = await SeenAtAsync(scope, ct).ConfigureAwait(false);
        var page = await ReadPageAsync(scope, size, null, ct).ConfigureAwait(false);
        var stale = outOfDate is null || currentUser.UserId is not { } userId
            ? null
            : (await outOfDate
                .FindAsync(await access.BuildProfileAsync(userId, ct).ConfigureAwait(false), documentId, sheetDefId, key, ct, sheetCopyId)
                .ConfigureAwait(false)).Facts;
        return new ChangesSinceSubmissionPage(
            at, seen.ToString(),
            new ChangesSinceSubmissionTotals(
                page.Count, page.MoreCells, mark.ResultChanges, mark.RowsWaitToAdd, mark.RowsWaitToRemove),
            page.Items, page.Next, stale, scope.MayMissEntries);
    }

    /// <summary>
    /// The token of the sheet as it is now, for an approval that brings none: read when the request begins, before its locks, so that what
    /// comes while it waits for them refuses it too. <c>null</c> — the sheet is not submitted.
    /// </summary>
    /// <param name="bounds">What the person may read.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<string?> SeenNowAsync(SubmittedSheetScope bounds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        var state = (await workflow.GetSheetsAsync(bounds.DocumentId, PeriodKey.Parse(bounds.PeriodKey), ct).ConfigureAwait(false))
            .FirstOrDefault(s => s.SheetDefId == bounds.SheetDefId && s.SheetCopyId == bounds.SheetCopyId);
        return state is { Status: DocumentStatus.Submitted, SubmittedAt: { } submittedAt }
            ? (await SeenAtAsync(bounds with { SubmittedAt = submittedAt }, ct).ConfigureAwait(false)).Seen.ToString()
            : null;
    }

    private async Task<(Seen Seen, SubmittedSheetMark Mark)> SeenAtAsync(SubmittedSheetScope scope, CancellationToken ct)
    {
        var mark = await store.ReadMarkAsync(scope, 0, ct).ConfigureAwait(false);
        var records = await store.CountRecordsAsync(scope, ct).ConfigureAwait(false);
        var rows = await RowRecordsAsync(scope, mark, ct).ConfigureAwait(false);
        return (new Seen(scope.SubmittedAt.Ticks, mark.DocumentRecords, records, mark.LastResultNote, mark.TableRowRecords, rows), mark);
    }

    /// <summary>The records of rows of the sheet; without any for its tables nothing is asked.</summary>
    private async Task<long> RowRecordsAsync(SubmittedSheetScope scope, SubmittedSheetMark mark, CancellationToken ct)
        => mark.TableRowRecords == 0 ? 0 : await store.CountRowRecordsAsync(scope, ct).ConfigureAwait(false);

    /// <summary>What the current person may read of the sheet; the moment of the submission is set by the caller.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="key">Period.</param>
    /// <param name="sheetCopyId">Copy of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="closed">Gets the columns that belong to another month, where the person may not see them.</param>
    public async Task<SubmittedSheetScope> ScopeAsync(
        long documentId, int sheetDefId, PeriodKey key, long? sheetCopyId, CancellationToken ct, ICollection<int>? closed = null)
    {
        var profile = await DocumentVisibility
            .RequireCardAsync(access, currentUser, documentId, key.Value, Permission, ct).ConfigureAwait(false);
        return await ScopeOfAsync(profile, documentId, sheetDefId, key, sheetCopyId, closed, ct).ConfigureAwait(false)
               ?? throw GetSheetActivityHandler.NotFound(documentId);
    }

    /// <summary>
    /// The same for an approval that brings no token: the mark is only compared on the server, so the right to approve is enough and the
    /// right to open documents (<see cref="Permission"/>), which the list on the screen needs, is not asked for.
    /// </summary>
    /// <param name="profile">The approver, whose right to approve this sheet is checked already.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="key">Period.</param>
    /// <param name="sheetCopyId">Copy of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> — no column of the sheet is readable: there is nothing to compare.</returns>
    public Task<SubmittedSheetScope?> ScopeOfApproverAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey key, long? sheetCopyId, CancellationToken ct)
        => ScopeOfAsync(profile, documentId, sheetDefId, key, sheetCopyId, closed: null, ct);

    private async Task<SubmittedSheetScope?> ScopeOfAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey key, long? sheetCopyId, ICollection<int>? closed,
        CancellationToken ct)
    {
        var anyPeriod = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriod.InPeriod(key);
        var columns = readable.VisibleColumnIdsOfSheet(sheetDefId);
        if (readable.SheetCodeOf(sheetDefId) is null || columns is null)
        {
            return null;
        }

        var owners = await OwnerPeriodColumns
            .CollectAsync(monthRouter, metadata, anyPeriod, documentId, key, columns, ct, sheetDefId: sheetDefId, closed: closed)
            .ConfigureAwait(false);
        (columns, owners, _, var mayMiss) = await GetSheetActivityHandler
            .WithLineageAsync(columnPaths, anyPeriod, key.Value, columns, owners, otherPeriods: null, documentId, ct).ConfigureAwait(false);
        var otherMonths = sheetCopyId is null
            ? (await RowMonthsAsync(documentId, sheetDefId, key, ct).ConfigureAwait(false))
                .Where(r => r.Month != key.Value % 100).Select(r => r.Row).ToList()
            : null;
        return new SubmittedSheetScope(documentId, sheetDefId, key.Value, sheetCopyId, default, columns, owners, otherMonths) { MayMissEntries = mayMiss };
    }

    /// <summary>
    /// A year table with its months in rows is kept whole in one month, and an approval protects the rows of its own month. A change of
    /// another month's row is for the person who approves that month. A copy of the sheet keeps a table of its own in every month.
    /// </summary>
    /// <returns>The rows of the sheet that have a month, with it; the list and the frames of the grid go by the same answer.</returns>
    internal async Task<IReadOnlyList<(RowOfTable Row, int Month)>> RowMonthsAsync(
        long documentId, int sheetDefId, PeriodKey key, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true } || metadata is null
            || await monthRouter.GetDocumentAsync(documentId, key, ct).ConfigureAwait(false) is not { } document)
        {
            return [];
        }

        var snapshot = await metadata.GetAsync(document.TemplateVersionId, ct).ConfigureAwait(false);
        return
        [
            .. from table in snapshot.Sheets.Where(s => s.Id == sheetDefId).SelectMany(s => s.Tables)
               where RowMonths.Has(table) && monthRouter.AppliesToTable(table)
               from row in table.Rows
               let month = row.IsDeleted ? null : RowMonths.Of(snapshot, table.Id, row.RowKeyValue)
               where month is not null
               select (new RowOfTable(table.Id, row.RowKeyValue), month.Value),
        ];
    }

    /// <summary>
    /// Counts the records of the sheet before its lock is taken, for <see cref="EnsureSeenAsync"/>: everybody who writes into the sheet
    /// waits for that lock, and the count grows with the changes of the sheet (292,000 of them: 3.7 s of CPU on a copy, when each was still looked
    /// up in the journal; now two indexes are read).
    /// </summary>
    /// <param name="scope">What the person may read.</param>
    /// <param name="seen">Token of the list on the screen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The count and the state of the journal it belongs to; <c>null</c> — not a token.</returns>
    /// <remarks>
    /// The mark is read before the count: while the journal still has the marked number of records under the lock, nothing has been written
    /// since, so the count holds. When something is written during the count, it is counted again, <see cref="CountsAhead"/> times at most;
    /// what comes after that is counted under the lock.
    /// </remarks>
    public async Task<SheetRecordsAhead?> CountAheadAsync(SubmittedSheetScope scope, string seen, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(seen);
        if (Seen.Parse(seen) is not { } known || known.SubmittedTicks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        var then = scope with { SubmittedAt = new DateTime(known.SubmittedTicks, DateTimeKind.Utc) };
        var ahead = new SheetRecordsAhead(
            known.SubmittedTicks, known.DocumentRecords, known.SheetRecords, known.TableRowRecords, known.RowRecords);
        for (var count = 0; count < CountsAhead; count++)
        {
            var mark = await store.ReadMarkAsync(then, known.ResultNote, ct).ConfigureAwait(false);
            var (sameCells, sameRows) = (mark.DocumentRecords == ahead.DocumentRecords, mark.TableRowRecords == ahead.TableRowRecords);
            if (sameCells && sameRows)
            {
                break;
            }

            ahead = new SheetRecordsAhead(
                known.SubmittedTicks,
                mark.DocumentRecords,
                sameCells ? ahead.SheetRecords : await store.CountRecordsAsync(then, ct).ConfigureAwait(false),
                mark.TableRowRecords,
                sameRows ? ahead.RowRecords : await RowRecordsAsync(then, mark, ct).ConfigureAwait(false));
        }

        return ahead;
    }

    /// <summary>Refuses the approval when something was written after the person had read the list.</summary>
    /// <param name="scope">What the person may read.</param>
    /// <param name="state">State of the sheet, read under its exclusive lock.</param>
    /// <param name="seen">Token of the list on the screen.</param>
    /// <param name="ahead">What was counted before the lock (<see cref="CountAheadAsync"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException">Numbers have changed since.</exception>
    public async Task EnsureSeenAsync(
        SubmittedSheetScope scope, ApprovalState state, string seen, SheetRecordsAhead? ahead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(seen);
        if (state.SubmittedAt is not { } submittedAt)
        {
            return;
        }

        // A token of another submission (or a broken one) can't be subtracted: everything since this submission is new.
        var known = Seen.Parse(seen) is { } parsed && parsed.SubmittedTicks == submittedAt.Ticks ? parsed : null;
        var now = scope with { SubmittedAt = submittedAt };
        var mark = await store.ReadMarkAsync(now, known?.ResultNote ?? 0, ct).ConfigureAwait(false);
        var counted = ahead is not null && ahead.SubmittedTicks == submittedAt.Ticks ? ahead : null;

        // Rows are counted again only when a record came for the tables of the sheet; it may belong to another copy of it.
        var rows = known is not null && mark.TableRowRecords == known.TableRowRecords ? known.RowRecords
            : counted is not null && counted.TableRowRecords == mark.TableRowRecords ? counted.RowRecords
            : await RowRecordsAsync(now, mark, ct).ConfigureAwait(false);
        var sameButCells = known is not null && mark.LastResultNote == known.ResultNote && rows == known.RowRecords;
        if (sameButCells && mark.DocumentRecords == known!.DocumentRecords)
        {
            return;
        }

        // Something was written into the document in these months; whether into this sheet, only its own records tell.
        var records = counted is not null && counted.DocumentRecords == mark.DocumentRecords
            ? counted.SheetRecords
            : await store.CountRecordsAsync(now, ct).ConfigureAwait(false);
        if (sameButCells && records == known!.SheetRecords)
        {
            return;
        }

        throw new ConcurrencyConflictException(
            Domain.Errors.ErrorCodes.DocumentSubmitted,
            "Numbers of the sheet changed after the person who approves had read them; the decision is not recorded.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ChangedSinceSeenMessageKey,
                ["count"] = Math.Max(1, records - (known?.SheetRecords ?? 0) + mark.ResultChanges).ToString(CultureInfo.InvariantCulture),
                ["seenChanges"] = new Seen(
                    submittedAt.Ticks, mark.DocumentRecords, records, mark.LastResultNote, mark.TableRowRecords, rows).ToString(),
            });
    }

    /// <summary>What a list was read at; travels to the screen and back as a text.</summary>
    private sealed record Seen(
        long SubmittedTicks, long DocumentRecords, long SheetRecords, long ResultNote, long TableRowRecords, long RowRecords)
    {
        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"{SubmittedTicks}-{DocumentRecords}-{SheetRecords}-{ResultNote}-{TableRowRecords}-{RowRecords}");

        public static Seen? Parse(string text)
        {
            var parts = text.Trim().Split('-');
            var numbers = new long[6];
            if (parts.Length != numbers.Length)
            {
                return null;
            }

            for (var i = 0; i < numbers.Length; i++)
            {
                if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                {
                    return null;
                }
            }

            return new Seen(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5]);
        }
    }

    private async Task<(IReadOnlyList<SheetActivityItem> Items, string? Next, int Count, bool MoreCells)> ReadPageAsync(
        SubmittedSheetScope scope, int size, JournalPosition? after, CancellationToken ct)
    {
        var read = await store.ReadCellsAsync(scope, size + 1, RecordsPerPage, after, ct).ConfigureAwait(false);
        var stopped = read.Cells.Count > size ? new JournalPosition(read.Cells[size - 1].ChangedAt, read.Cells[size - 1].Id) : read.ReadUpTo;
        var cells = await LookupValueLabels.WithLabelsAsync([.. read.Cells.Take(size)], registries, ct).ConfigureAwait(false);
        cells = await CellChangeRowPositions.WithScreenPositionsAsync(cells, rowStore, metadata, ct).ConfigureAwait(false);
        return (
            [.. cells.Select(SheetActivityQuery.ToItem)], stopped is { } s ? ActivityCursor.Encode(s.At, CellTag, s.Id) : null,
            read.Count, read.ReadUpTo is not null);
    }
}
