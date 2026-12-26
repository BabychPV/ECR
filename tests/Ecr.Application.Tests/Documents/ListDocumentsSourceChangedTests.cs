using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ F5-R (D-570, рішення людини P-1122-4): рядок переліку документів несе затверджені періоди, чиє джерело змінилося після
/// затвердження (<c>sourceChangedPeriods</c>). The candidates cost no query: with a period - a document with an approved sheet; with a
/// year - every cell of the strip that can have one. The reader decides per approved sheet, as the panel does.
/// </summary>
/// <remarks>
/// Without the call of <c>MarkSourceChangedAsync</c> the first test is red; with "all sheets approved" as the condition - the second.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Decision", "D-570")]
public sealed class ListDocumentsSourceChangedTests
{
    private const int UserId = 7;
    private static readonly int[] FirstQuarter = [202601, 202602, 202603];

    private const int Period = 202603;

    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly ISourceIssueReader _reader = Substitute.For<ISourceIssueReader>();

    public ListDocumentsSourceChangedTests()
    {
        _user.UserId.Returns(UserId);
        var profile = new AccessBuilder { UserId = UserId }
            .Permission(ListDocumentsHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build();
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
    }

    [Fact]
    public async Task Затверджений_документ_зі_зміненим_джерелом_позначено()
    {
        Page(Doc(1, "Approved"), Doc(2, "Approved"));
        _reader.ListSourceChangedPeriodsAsync(Arg.Any<IReadOnlyDictionary<long, IReadOnlyList<int>>>(), Arg.Any<CancellationToken>())
            .Returns(Changed((1, null)));

        var result = await Handler(_reader).HandleAsync(null, Period, null, mine: false, hasLateEdits: null, new CursorRequest(50), default);

        Assert.Equal([Period], result.Items.Single(d => d.Id == 1).SourceChangedPeriods);
        Assert.Null(result.Items.Single(d => d.Id == 2).SourceChangedPeriods);
    }

    [Fact]
    public async Task Candidates_are_the_periods_that_can_have_an_approved_sheet()
    {
        var year = Doc(3, "Draft") with
        {
            Sheets = [],
            PeriodStates =
            [
                new DocumentPeriodState(202601, "Approved"), new DocumentPeriodState(202602, "Submitted"),
                new DocumentPeriodState(202603, "PartlySubmitted"), new DocumentPeriodState(202604, "Draft"),
                new DocumentPeriodState(202605, "NoApproval"),
            ],
        };
        Page(Doc(1, "Approved"), Doc(2, "Approved", "Submitted"), year, Doc(4, "Submitted", "Draft"));
        _reader.ListSourceChangedPeriodsAsync(Arg.Any<IReadOnlyDictionary<long, IReadOnlyList<int>>>(), Arg.Any<CancellationToken>())
            .Returns(Changed());

        await Handler(_reader).HandleAsync(null, Period, null, mine: false, hasLateEdits: null, new CursorRequest(50), default);

        await _reader.Received(1).ListSourceChangedPeriodsAsync(
            Arg.Is<IReadOnlyDictionary<long, IReadOnlyList<int>>>(a =>
                a.Count == 3 && a[1].Count == 1 && a[1][0] == Period && a[2].Count == 1 && a[2][0] == Period
                && a[3].SequenceEqual(FirstQuarter)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Без_затверджених_читача_не_питають_і_без_читача_позначки_немає()
    {
        Page(Doc(1, "Submitted"));
        await Handler(_reader).HandleAsync(null, Period, null, mine: false, hasLateEdits: null, new CursorRequest(50), default);
        Assert.Empty(_reader.ReceivedCalls());

        Page(Doc(1, "Approved"));
        var result = await Handler(null).HandleAsync(null, Period, null, mine: false, hasLateEdits: null, new CursorRequest(50), default);
        Assert.Null(Assert.Single(result.Items).SourceChangedPeriods);
    }

    /// <summary>
    /// doc-list-source-issue-kinds: the source changed after an approval — the number does not include it, so it is «at least». Otherwise
    /// what the store counted stays. No number, no mark.
    /// </summary>
    [Fact]
    public async Task Number_is_at_least_when_the_source_changed_after_an_approval()
    {
        Page(
            Doc(1, "Approved") with { ErrorCount = 2, WarningCount = 1, IssuesAtLeast = false },
            Doc(2, "Approved") with { ErrorCount = 0, WarningCount = 0, IssuesAtLeast = false },
            Doc(3, "Approved"),
            Doc(4, "Draft") with { ErrorCount = 0, WarningCount = 0, IssuesAtLeast = true });
        _reader.ListSourceChangedPeriodsAsync(Arg.Any<IReadOnlyDictionary<long, IReadOnlyList<int>>>(), Arg.Any<CancellationToken>())
            .Returns(Changed((1, null), (3, null)));

        var result = await Handler(_reader).HandleAsync(null, Period, null, mine: false, hasLateEdits: null, new CursorRequest(50), default);

        Assert.Equal(new bool?[] { true, false, null, true }, result.Items.Select(d => d.IssuesAtLeast));
    }

    /// <summary>
    /// Documents with a sheet of their own, with both and with the month as a whole: the list marks those for which the panel has a row
    /// (<c>GetCalculationIssuesSourceIssuesTests.Only_visible_approved_sheets_are_named</c>), with one question for all of them.
    /// </summary>
    /// <remarks>Red before the repair: every document is marked.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task The_list_and_the_panel_give_the_same_answer()
    {
        var template = new TemplateBuilder();
        var (first, second) = (template.Sheet("S0"), template.Sheet("S1"));
        template.Table(first, "T1");
        template.Table(second, "T2");
        var profile = new AccessBuilder { UserId = UserId }
            .Permission(ListDocumentsHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Sheet, second.Id)
            .Build();
        var scope = DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build());
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        _access.ReadScopeAsync(profile, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(scope);
        _access.ReadScopesAsync(profile, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(id => id, _ => scope));
        Page(Doc(1, "Approved", "Approved"), Doc(2, "Approved", "Approved"), Doc(3, "Approved", "Approved"));
        _reader.ListSourceChangedPeriodsAsync(Arg.Any<IReadOnlyDictionary<long, IReadOnlyList<int>>>(), Arg.Any<CancellationToken>())
            .Returns(Changed((1, [second.Id]), (2, [first.Id, second.Id]), (3, null)));

        var result = await Handler(_reader).HandleAsync(null, Period, null, mine: false, hasLateEdits: null, new CursorRequest(50), default);

        Assert.Equal(["2: 202603", "3: 202603"], result.Items
            .Where(d => d.SourceChangedPeriods is not null)
            .Select(d => $"{d.Id}: {string.Join(", ", d.SourceChangedPeriods!)}"));
        await _access.Received(1).ReadScopesAsync(profile, Arg.Is<IReadOnlyCollection<long>>(ids => ids.Count == 3), Arg.Any<CancellationToken>());
    }

    private static Dictionary<long, IReadOnlyList<SourceChangedPeriod>> Changed(params (long DocumentId, IReadOnlyList<int>? Sheets)[] documents)
        => documents.ToDictionary(d => d.DocumentId, d => (IReadOnlyList<SourceChangedPeriod>)[new SourceChangedPeriod(Period, d.Sheets)]);

    private ListDocumentsHandler Handler(ISourceIssueReader? reader)
        => new(_documents, _access, _user, Substitute.For<IDocumentListSummaryStore>(), sourceIssues: reader);

    private static DocumentSummary Doc(long id, params string[] states)
        => new(
            id, AccessBuilder.ProjectId, $"D{id}", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), states.Length,
            states.Select((s, i) => (Code: $"S{i}", State: s)).ToDictionary(x => x.Code, x => x.State),
            Sheets: [.. states.Select((s, i) => new DocumentSheetState($"S{i}", new LocalizedText(new Dictionary<string, string> { ["en"] = "S" }), s))]);

    private void Page(params DocumentSummary[] items)
        => _documents.ListAsync(
                Arg.Any<int?>(), Arg.Any<PeriodKeyFilter>(), Arg.Any<DocumentListFilter>(),
                Arg.Any<CursorRequest>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<DocumentSummary>(items, NextCursor: null, TotalCount: null));
}
