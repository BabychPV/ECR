// src/Ecr.Application/Documents/Waiting/WaitingIssues.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Waiting;

/// <summary>Values of sources that the same approved periods hold back, as one issue of the document.</summary>
/// <param name="Blocking">All periods that hold the values back: they are written when all of them are reopened; empty — none the reader may see.</param>
/// <param name="OtherSheet">A sheet or period the reader may not see holds them back too.</param>
/// <param name="State"><c>Waiting</c>, <c>BeingWritten</c> or <c>Stuck</c>.</param>
/// <param name="Left">A person has decided to leave the approved values: not counted, only to be found again.</param>
/// <param name="Count">How many values.</param>
/// <param name="Since">Since when the oldest of them waits (UTC).</param>
/// <param name="Stamp">What the reader sees; sent back with the decision.</param>
/// <param name="LeftAt">When it was decided (UTC).</param>
/// <param name="LeftBy">Who decided.</param>
/// <param name="Values">The first of them, a hundred at most; the next ones are asked for in pages.</param>
/// <param name="HiddenCount">Left as approved, in tables and columns the reader may not see: how many, nothing else.</param>
public sealed record WaitingIssueDto(
    IReadOnlyList<WaitingBlockingPeriodDto> Blocking, bool OtherSheet, string State, bool Left, int Count, DateTime Since,
    string Stamp, DateTime? LeftAt, string? LeftBy, IReadOnlyList<WaitingIssueValueDto> Values, int HiddenCount);

/// <summary>Some of the values of one issue.</summary>
/// <param name="Total">How many values the issue has.</param>
/// <param name="Items">A hundred of them at most, in the order of the issue.</param>
public sealed record WaitingValuesPageDto(int Total, IReadOnlyList<WaitingIssueValueDto> Items);

/// <summary>An approved period that holds values back.</summary>
/// <param name="SheetCode">Sheet to reopen.</param>
/// <param name="SheetDefId">The same sheet, for the action.</param>
/// <param name="SheetCopyId">Its copy.</param>
/// <param name="PeriodKey">Period to reopen.</param>
/// <param name="CanDecide">The reader has the right to reopen it, and so may also leave the approved values.</param>
public sealed record WaitingBlockingPeriodDto(string? SheetCode, int SheetDefId, long? SheetCopyId, int PeriodKey, bool CanDecide);

/// <summary>One cell of an issue about waiting values.</summary>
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
/// <param name="LeftAt">When the approved value was left (UTC); <c>null</c> — the question is open.</param>
/// <param name="LeftBy">Who left it.</param>
public sealed record WaitingIssueValueDto(
    string? SheetCode, string TableCode, long? SheetCopyId, int PeriodKey, bool Shared, string RowKey, string ColumnCode, string DataType,
    int? Scale, bool RowExists, string? Approved, string? Source, string? SourceName, string Reason, DateTime? LeftAt, string? LeftBy);

/// <summary>What the person has seen against what there is now.</summary>
public enum WaitingMatch
{
    /// <summary>The same.</summary>
    Same = 0,

    /// <summary>The source has brought other values.</summary>
    SourceChanged = 1,

    /// <summary>The approval or the approved values are others.</summary>
    ApprovalChanged = 2,

    /// <summary>Somebody has already decided the same.</summary>
    AlreadyDecided = 3,

    /// <summary>The list is another one: more or fewer cells, or none.</summary>
    ListChanged = 4,
}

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
            .Where(i => i.Blocking.Any(b => periodKeys.Contains(b.PeriodKey))
                        || i.Values.Any(v => found.Rows[v].Shared || periodKeys.Contains(v.PeriodKey)))
            .Where(i => i.Blocking.Any(b => b.CopyId == sheetCopyId) || i.Values.Any(v => found.Rows[v].SheetCopyId == sheetCopyId))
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
                    [
                        .. i.Blocking.Select(b => new WaitingBlockingPeriodDto(
                            found.ScopeOf(b.PeriodKey).SheetCodeOf(b.SheetDefId), b.SheetDefId, b.CopyId, b.PeriodKey, decide.Contains(b))),
                    ],
                    i.OtherSheet,
                    i.State.ToString(),
                    i.Left,
                    i.Values.Count,
                    i.Values.Min(v => v.Since),
                    i.Stamp,
                    last?.LeftAt,
                    last is null ? null : found.Rows[last].LeftBy,
                    found.Shown(i, 0),
                    i.Left ? i.Hidden : 0);
            }),
        ];
    }

    /// <summary>The next values of an issue the reader has on the screen.</summary>
    /// <param name="profile">Reader.</param>
    /// <param name="documentId">Document; the reader may see it.</param>
    /// <param name="periodKey">Period on the screen; of a yearly document any of its year.</param>
    /// <param name="stamp">The issue.</param>
    /// <param name="left">It is left as approved, or still open.</param>
    /// <param name="skip">How many values the reader has already.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> — there is no such issue any more.</returns>
    public async Task<WaitingValuesPageDto?> PageAsync(
        AccessProfile profile, long documentId, int periodKey, string stamp, bool left, int skip, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var found = await FindAsync(profile, documentId, [periodKey], ct).ConfigureAwait(false);
        return found.Issues.FirstOrDefault(i => i.Left == left && string.Equals(i.Stamp, stamp, StringComparison.Ordinal)) is { } issue
            ? new WaitingValuesPageDto(issue.Values.Count, found.Shown(issue, skip))
            : null;
    }

    /// <summary>The issue a person decides about, as it is now.</summary>
    /// <param name="profile">Reader.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="blocking">One of the periods that hold the values back.</param>
    /// <param name="stamp">What the person has seen.</param>
    /// <param name="left">The issue is already left as approved, or it is still open.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The issue with what stands in its cells, or what has changed meanwhile.</returns>
    public async Task<(WaitingMatch Match, WaitingValueIssue? Issue, IReadOnlyList<WaitingDecidedCell> Cells)> MatchAsync(
        AccessProfile profile, long documentId, WaitingBlockingPeriod blocking, string stamp, bool left, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(stamp);
        var found = await FindAsync(profile, documentId, [blocking.PeriodKey], ct).ConfigureAwait(false);
        var here = found.Issues.Where(i => i.State == WaitingValueState.Waiting && i.Blocking.Contains(blocking)).ToList();
        if (here.Find(i => i.Left == left && string.Equals(i.Stamp, stamp, StringComparison.Ordinal)) is { } issue)
        {
            return (WaitingMatch.Same, issue, [.. issue.Values.Select(v => new WaitingDecidedCell(v, found.Rows[v].ApprovedText))]);
        }

        if (here.Exists(i => i.Left != left && string.Equals(i.Stamp, stamp, StringComparison.Ordinal)))
        {
            return (WaitingMatch.AlreadyDecided, null, []);
        }

        var seen = stamp.Split('.');
        var match = seen.Length != 2 ? WaitingMatch.ListChanged
            : here.Exists(i => string.Equals(i.Stamp.Split('.')[0], seen[0], StringComparison.Ordinal)) ? WaitingMatch.ApprovalChanged
            : here.Exists(i => string.Equals(i.Stamp.Split('.')[1], seen[1], StringComparison.Ordinal)) ? WaitingMatch.SourceChanged
            : WaitingMatch.ListChanged;
        return (match, null, []);
    }

    private async Task<Found> FindAsync(
        AccessProfile profile, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // A value of the year is kept once, in another period than the one that is on the screen or holds it back.
        var years = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var period in periodKeys.Select(p => new PeriodKey(p)).Where(p => p.IsValid).DistinctBy(p => p.Year))
        {
            if (await YearAsync(documentId, period, ct).ConfigureAwait(false) is { Count: > 0 } months)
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
        var visible = (await DocumentVisibility.VisiblePeriodsAsync(access, profile, documents, documentId, all, ct).ConfigureAwait(false)).ToHashSet();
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
                period => years.GetValueOrDefault(new PeriodKey(period).Year) ?? [period],
                value => rows[value].ApprovedText,
                visible.Contains),
            clock.UtcNow);
        return found with { Issues = issues };
    }

    /// <summary>
    /// The periods that show one value of the year, by the rule of the runs that write it: every document of the yearly layout, and with the
    /// routing of all versions any table with months in columns.
    /// </summary>
    private async Task<IReadOnlyList<int>?> YearAsync(long documentId, PeriodKey period, CancellationToken ct)
    {
        if (await YearDocumentPeriods.ResolveAsync(monthRouter, documentId, period, ct).ConfigureAwait(false) is { } months)
        {
            return months;
        }

        return monthRouter is { AllVersions: true }
               && await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is { } document
            ? await monthRouter.YearPeriodKeysAsync(document.ProjectId, period.Year, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Periods the reader may reopen: exactly the check of the reopening itself, so "Leave as approved" is offered to nobody else.
    /// </summary>
    private async Task<HashSet<WaitingBlockingPeriod>> DecidableAsync(
        AccessProfile profile, long documentId, IReadOnlyList<WaitingValueIssue> issues, CancellationToken ct)
    {
        var result = new HashSet<WaitingBlockingPeriod>();
        var asked = issues.Where(i => i.State == WaitingValueState.Waiting).SelectMany(i => i.Blocking).Distinct()
            .GroupBy(b => (b.SheetDefId, b.CopyId)).ToList();
        if (asked.Count == 0 || !await ReopenDocumentHandler.MayReturnAsync(access, documents, profile, documentId, ct).ConfigureAwait(false))
        {
            return result;
        }

        foreach (var sheet in asked)
        {
            var rights = await access
                .SheetPeriodRightsAsync(
                    profile, documentId, sheet.Key.SheetDefId, sheet.Key.CopyId, [], [], [.. sheet.Select(b => new PeriodKey(b.PeriodKey))], ct)
                .ConfigureAwait(false);
            foreach (var period in rights.Reopen)
            {
                result.Add(new WaitingBlockingPeriod(sheet.Key.SheetDefId, sheet.Key.CopyId, period));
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

        public IReadOnlyList<WaitingIssueValueDto> Shown(WaitingValueIssue issue, int skip)
            =>
            [
                .. issue.Values.Skip(skip).Take(ShownValues).Select(v => Rows[v]).Select(r => new WaitingIssueValueDto(
                    ScopeOf(r.Value.PeriodKey).SheetCodeOf(r.SheetDefId), r.TableCode, r.SheetCopyId, r.Value.PeriodKey,
                    r.Shared, r.Value.RowKey, r.ColumnCode, r.DataType.ToString(), r.Scale, r.RowExists, r.Approved, r.Source, r.SourceName,
                    r.Value.Reason.ToString(), issue.Left ? r.Value.LeftAt : null, issue.Left ? r.LeftBy : null)),
            ];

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
