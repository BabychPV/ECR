// src/Ecr.Application/Documents/Waiting/WaitingIssues.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Waiting;

/// <summary>Values of sources that wait for an approved period, as an issue of the document.</summary>
/// <param name="SheetCode">Sheet to reopen; <c>null</c> — a sheet the reader may not see, or nothing blocks any more.</param>
/// <param name="SheetDefId">The same sheet, for the action.</param>
/// <param name="SheetCopyId">Its copy.</param>
/// <param name="PeriodKey">Period to reopen; <c>null</c> — as above.</param>
/// <param name="State"><c>Waiting</c>, <c>BeingWritten</c> or <c>Stuck</c>.</param>
/// <param name="Left">A person has decided to leave the approved values: not counted, only to be found again.</param>
/// <param name="CanDecide">The reader has the right to reopen the period, and so may also leave the approved values.</param>
/// <param name="Count">How many values.</param>
/// <param name="Since">Since when the oldest of them waits (UTC).</param>
/// <param name="Stamp">What the reader sees; sent back with the decision.</param>
/// <param name="LeftAt">When it was decided (UTC).</param>
/// <param name="LeftBy">Who decided.</param>
/// <param name="Values">The first of them, a hundred at most.</param>
public sealed record WaitingIssueDto(
    string? SheetCode, int? SheetDefId, long? SheetCopyId, int? PeriodKey, string State, bool Left, bool CanDecide, int Count, DateTime Since,
    string Stamp, DateTime? LeftAt, string? LeftBy, IReadOnlyList<WaitingIssueValueDto> Values);

/// <summary>One cell of <see cref="WaitingIssueDto"/>.</summary>
/// <param name="SheetCode">Sheet of the cell; not always the one to reopen.</param>
/// <param name="TableCode">Table.</param>
/// <param name="SheetCopyId">Copy of the sheet of the cell.</param>
/// <param name="PeriodKey">Period of the cell.</param>
/// <param name="Shared">The value belongs to every period of the year.</param>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="DataType">Type of the column: how to show the two values.</param>
/// <param name="Scale">Digits after the point the table shows; <c>null</c> — not a number.</param>
/// <param name="RowExists">Whether the row is in the table; <c>false</c> — the source brings a new one.</param>
/// <param name="Approved">What stands in the cell; <c>null</c> — it is empty.</param>
/// <param name="Source">What the source has; <c>null</c> — it clears the cell.</param>
/// <param name="SourceName">Name of the source.</param>
/// <param name="Reason">Why the last run did not write it.</param>
public sealed record WaitingIssueValueDto(
    string? SheetCode, string TableCode, long? SheetCopyId, int PeriodKey, bool Shared, string RowKey, string ColumnCode, string DataType,
    int? Scale, bool RowExists, string? Approved, string? Source, string? SourceName, string Reason);

/// <summary>Builds <see cref="WaitingIssueDto"/> for one reader.</summary>
public sealed class WaitingIssues(
    IWaitingIssueReader reader, IAccessDecisionService access, IDocumentStore documents, ICurrentUser currentUser, IClock clock,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Values named in one issue; the count is always complete.</summary>
    public const int ShownValues = 100;

    /// <summary>The issues of the document in the periods the reader has open.</summary>
    /// <param name="profile">Reader.</param>
    /// <param name="documentId">Document; the reader may see it.</param>
    /// <param name="periodKeys">Periods on the screen.</param>
    /// <param name="sheetCopyId">Copy on the screen; <c>null</c> — the original sheets.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> — nothing waits.</returns>
    public async Task<IReadOnlyList<WaitingIssueDto>?> ListAsync(
        AccessProfile profile, long documentId, IReadOnlyCollection<int> periodKeys, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(periodKeys);
        var found = await FindAsync(profile, documentId, periodKeys, ct).ConfigureAwait(false);

        // One period on the screen: what holds a value back in it, and the cells of it. A value of the year is stored in one period only
        // and is on the screen in all of them.
        var shown = found.Issues
            .Where(i => (i.BlockingPeriod is { } blocking && periodKeys.Contains(blocking))
                        || i.Values.Any(v => found.Rows[v].Shared || periodKeys.Contains(v.PeriodKey)))
            .Where(i => i.BlockingCopyId == sheetCopyId || i.Values.Any(v => found.Rows[v].SheetCopyId == sheetCopyId))
            .ToList();
        if (shown.Count == 0)
        {
            return null;
        }

        var decide = await DecidableAsync(profile, documentId, shown, ct).ConfigureAwait(false);
        return
        [
            .. shown.Select(i =>
            {
                var last = i.Left ? i.Values.MaxBy(v => v.LeftAt) : null;
                return new WaitingIssueDto(
                    i.BlockingSheetDefId is { } sheet && i.BlockingPeriod is { } period ? found.ScopeOf(period).SheetCodeOf(sheet) : null,
                    i.BlockingSheetDefId,
                    i.BlockingCopyId,
                    i.BlockingPeriod,
                    i.State.ToString(),
                    i.Left,
                    i.BlockingSheetDefId is { } own && i.BlockingPeriod is { } month && decide.Contains((own, i.BlockingCopyId, month)),
                    i.Values.Count,
                    i.Values.Min(v => v.Since),
                    i.StampOf(),
                    last?.LeftAt,
                    last is null ? null : found.Rows[last].LeftBy,
                    [
                        .. i.Values.Take(ShownValues).Select(v => found.Rows[v]).Select(r => new WaitingIssueValueDto(
                            found.ScopeOf(r.Value.PeriodKey).SheetCodeOf(r.SheetDefId), r.TableCode, r.SheetCopyId, r.Value.PeriodKey,
                            r.Shared, r.Value.RowKey, r.ColumnCode, r.DataType.ToString(), r.Scale, r.RowExists, r.Approved, r.Source, r.SourceName,
                            r.Value.Reason.ToString())),
                    ]);
            }),
        ];
    }

    /// <summary>The group of one sheet and period as the person sees it now, and when its approval was; <c>null</c> — there is none.</summary>
    /// <param name="profile">Reader.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet that is approved.</param>
    /// <param name="sheetCopyId">Its copy.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="left">The group already left as approved, or the one that is still an issue.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<(WaitingValueIssue? Issue, DateTime? ApprovedAt)> FindOneAsync(
        AccessProfile profile, long documentId, int sheetDefId, long? sheetCopyId, int periodKey, bool left, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var found = await FindAsync(profile, documentId, [periodKey], ct).ConfigureAwait(false);
        var issue = found.Issues.FirstOrDefault(
            i => i.State == WaitingValueState.Waiting && i.Left == left && i.BlockingSheetDefId == sheetDefId
                 && i.BlockingCopyId == sheetCopyId && i.BlockingPeriod == periodKey);
        return (issue, issue?.LatestApproval(found.StateOf));
    }

    private async Task<Found> FindAsync(
        AccessProfile profile, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // A sheet of the year keeps a value once, in another period than the one that is on the screen or holds it back.
        var years = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var period in periodKeys.Select(p => new PeriodKey(p)).Where(p => p.IsValid).DistinctBy(p => p.Year))
        {
            if (await YearDocumentPeriods.ResolveAsync(monthRouter, documentId, period, ct).ConfigureAwait(false) is { } months)
            {
                years[period.Year] = months;
            }
        }

        var all = periodKeys.Concat(years.Values.SelectMany(m => m)).Distinct().ToList();
        var facts = await reader.ReadAsync(documentId, all, currentUser.Language, ct).ConfigureAwait(false);
        var rows = new Dictionary<WaitingCellValue, WaitingIssueRow>(ReferenceEqualityComparer.Instance);
        foreach (var row in facts.Rows)
        {
            rows[row.Value] = row;
        }

        if (rows.Count == 0)
        {
            return new Found([], rows, facts, null);
        }

        // Whoever sees only some periods of the document hears nothing of the cells and sheets of the others.
        var visible = (await DocumentVisibility.VisiblePeriodsAsync(access, profile, documentId, all, ct).ConfigureAwait(false)).ToHashSet();
        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var found = new Found([], rows, facts, scope);
        var issues = WaitingValueIssue.Of(
            facts.Rows.Select(r => r.Value),
            found.StateOf,
            new WaitingValueSight(
                (table, column, period) => visible.Contains(period) && found.ScopeOf(period).CanReadTable(table)
                                           && found.ScopeOf(period).CanReadColumn(column),
                (sheet, period) => visible.Contains(period) && found.ScopeOf(period).CanReadSheet(sheet),
                value => rows[value].Shared,
                period => years.GetValueOrDefault(new PeriodKey(period).Year) ?? [period]),
            clock.UtcNow);
        return found with { Issues = issues };
    }

    /// <summary>
    /// Periods the reader may reopen: exactly the check of the reopening itself, so "Leave as approved" is offered to nobody else.
    /// </summary>
    private async Task<HashSet<(int SheetDefId, long? CopyId, int PeriodKey)>> DecidableAsync(
        AccessProfile profile, long documentId, IReadOnlyList<WaitingValueIssue> issues, CancellationToken ct)
    {
        var result = new HashSet<(int SheetDefId, long? CopyId, int PeriodKey)>();
        var asked = issues
            .Where(i => i is { State: WaitingValueState.Waiting, BlockingSheetDefId: not null, BlockingPeriod: not null })
            .GroupBy(i => (Sheet: i.BlockingSheetDefId!.Value, Copy: i.BlockingCopyId))
            .ToList();
        if (asked.Count == 0 || !await ReopenDocumentHandler.MayReturnAsync(access, documents, profile, documentId, ct).ConfigureAwait(false))
        {
            return result;
        }

        foreach (var sheet in asked)
        {
            var rights = await access
                .SheetPeriodRightsAsync(
                    profile, documentId, sheet.Key.Sheet, sheet.Key.Copy, [], [],
                    [.. sheet.Select(i => i.BlockingPeriod!.Value).Distinct().Select(p => new PeriodKey(p))], ct)
                .ConfigureAwait(false);
            foreach (var period in rights.Reopen)
            {
                result.Add((sheet.Key.Sheet, sheet.Key.Copy, period));
            }
        }

        return result;
    }

    private sealed record Found(
        IReadOnlyList<WaitingValueIssue> Issues, IReadOnlyDictionary<WaitingCellValue, WaitingIssueRow> Rows, WaitingIssueFacts Facts,
        DocumentReadScope? Scope)
    {
        private readonly Dictionary<int, DocumentReadScope> _scopes = [];

        public WaitingSheetState? StateOf(int sheetDefId, long? copyId, int periodKey)
            => Facts.States.GetValueOrDefault((sheetDefId, copyId, periodKey));

        public DocumentReadScope ScopeOf(int periodKey)
        {
            if (!_scopes.TryGetValue(periodKey, out var scope))
            {
                _scopes[periodKey] = scope = Scope!.InPeriod(new PeriodKey(periodKey));
            }

            return scope;
        }
    }
}
