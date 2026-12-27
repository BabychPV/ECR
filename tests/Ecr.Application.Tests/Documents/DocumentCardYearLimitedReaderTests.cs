using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// fx-year-card: in the year layout the card's "results are stale" is about all twelve months, so a reader who may not see one of them
/// is told that it was not worked out - as in the calculation chip. Before, only the month of the card was looked at.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "fx-year-card-month-limited-role")]
public sealed class DocumentCardYearLimitedReaderTests
{
    private const long DocumentId = 577_401;
    private const int UserId = 9;
    private const int Period = 202609;

    [Theory]
    [InlineData(202609, 202610, true, true, true)]
    [InlineData(202609, 202610, true, false, true)] // "nothing is stale" tells about the hidden months as well
    [InlineData(202609, 202610, false, true, false)] // month layout: the month of the card is all it is about
    [InlineData(202601, 202612, true, true, false)] // limited to months, but every month of the year is open
    public async Task The_card_does_not_answer_for_months_the_reader_may_not_see(
        int from, int to, bool yearLayout, bool stored, bool undetermined)
    {
        var template = new TemplateBuilder();
        var table = template.Table(template.Sheet("S"), "T");
        template.Column(table, "C");
        var profile = NarrowedReader.Of(from, to);
        var limits = DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build());
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(limits);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        var layout = yearLayout ? nameof(TemplateLayout.YearWithMonthColumns) : nameof(TemplateLayout.PerMonthCopies);
        var documents = Substitute.For<IDocumentStore>();
        documents.FindWithoutStalenessAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(
                DocumentId, AccessBuilder.ProjectId, "DOC-YEAR", DateTime.UnixEpoch, 1, new Dictionary<string, string>(),
                ResultsStale: stored, PeriodKind: nameof(PeriodKind.Monthly), TemplateLayout: layout));
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(default, default, default, default)
            .ReturnsForAnyArgs(new CalculationFreshness(null, null));
        methodologies.GetCalculationFreshnessManyAsync(default, default!, default, default)
            .ReturnsForAnyArgs(new Dictionary<int, CalculationFreshness>());
        var stale = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), documents, Substitute.For<IDocumentSheetCopyStore>()));

        var card = await new GetDocumentHandler(documents, access, user, staleMonths: stale)
            .HandleAsync(DocumentId, Period, CancellationToken.None);

        Assert.NotNull(card);
        Assert.Equal(undetermined ? null : false, card.ResultsStale);
        Assert.Null(card.ResultsStaleSince);
        Assert.Equal(undetermined ? ResultsStaleUndeterminedReason.PartiallyHidden : null, card.ResultsStaleUndetermined);

        // No second read of the limits, and no work on months whose answer is not given.
        await access.Received(1).ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>());
        Assert.Equal(
            undetermined, !methodologies.ReceivedCalls().Any(c => c.GetMethodInfo().Name.StartsWith("GetCalculationFreshness", StringComparison.Ordinal)));
    }

    /// <summary>The months opened for the document and the states of its months: only of the months the role covers, whatever kind of role.</summary>
    [Theory]
    [InlineData(202609, 202610, true, new[] { 202609 })]
    [InlineData(202609, 202610, false, new[] { 202609 })]
    [InlineData(202601, 202612, true, new[] { 202603, 202609 })]
    public async Task The_card_and_the_list_name_only_the_months_of_the_reader(int from, int to, bool yearLayout, int[] expected)
    {
        var template = new TemplateBuilder();
        var table = template.Table(template.Sheet("S"), "T");
        template.Column(table, "C");
        var profile = NarrowedReader.Of(from, to);
        var limits = DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build());
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(limits);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var until = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var document = new DocumentSummary(
            DocumentId, AccessBuilder.ProjectId, "DOC-YEAR", DateTime.UnixEpoch, 1, new Dictionary<string, string>(),
            IncludedSheetCodes: ["S"], PeriodKind: nameof(PeriodKind.Monthly),
            TemplateLayout: yearLayout ? nameof(TemplateLayout.YearWithMonthColumns) : nameof(TemplateLayout.PerMonthCopies),
            PeriodStates: [new DocumentPeriodState(202603, "Draft"), new DocumentPeriodState(202609, "Approved")],
            ReopenedPeriods: [new DocumentReopenedPeriod(202603, until), new DocumentReopenedPeriod(202609, until)]);
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(document);

        var card = await new GetDocumentHandler(documents, access, user).HandleAsync(DocumentId, Period, CancellationToken.None);
        var row = Assert.Single(await DocumentSheetVisibility.ApplyAsync(
            access, profile, [document], periodKey: null, known: null, CancellationToken.None, year: 2026));

        Assert.Equal(expected, card!.ReopenedPeriods!.Select(r => r.PeriodKey));
        Assert.Equal(expected, row.ReopenedPeriods!.Select(r => r.PeriodKey));
        Assert.Equal(expected, row.PeriodStates!.Select(r => r.PeriodKey));
    }

    /// <summary>
    /// One closed month is enough, whatever the request is about: the month itself, another month, the year or no period. A month of a year
    /// that is not the one asked about closes nothing.
    /// </summary>
    [Theory]
    [InlineData(202605, null, false)]
    [InlineData(202606, null, false)]
    [InlineData(null, 2026, false)]
    [InlineData(null, null, false)]
    [InlineData(202706, null, true)]
    [InlineData(null, 2027, true)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task The_last_change_follows_the_closed_month_in_every_kind_of_request(int? periodKey, int? year, bool told)
    {
        var template = new TemplateBuilder();
        var sheet = template.Sheet("S");
        template.Column(template.Table(sheet, "T"), "C");
        var profile = NarrowedReader.ClosedIn(
            new AccessBuilder { UserId = 9 }.Permission("Document.View")
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            202605, $"{ResourceKind.Sheet}:{sheet.Id}");
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build()));
        var changed = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc);
        var document = new DocumentSummary(
            DocumentId, AccessBuilder.ProjectId, "DOC-YEAR", DateTime.UnixEpoch, 1, new Dictionary<string, string>(),
            ModifiedAt: changed, ModifiedByDisplayName: "Editor", IncludedSheetCodes: ["S"], ApproverDisplayName: "Approver",
            PeriodKind: nameof(PeriodKind.Monthly));

        var row = Assert.Single(await DocumentSheetVisibility.ApplyAsync(
            access, profile, [document], periodKey, known: null, CancellationToken.None, year));

        Assert.Equal(told ? changed : (DateTime?)null, row.ModifiedAt);
        Assert.Equal(told ? "Editor" : null, row.ModifiedByDisplayName);
        Assert.Equal(told ? "Approver" : null, row.ApproverDisplayName);
    }

    /// <summary>
    /// The last change and the last approval are those of all months of the document, so who sees only some of the months gets neither,
    /// also when the month of the request is open; a role limited to months that covers them all is no limit.
    /// </summary>
    [Theory]
    [InlineData(202609, 202610, false)]
    [InlineData(202601, 202612, true)]
    public async Task The_last_change_is_told_only_to_who_sees_every_month(int from, int to, bool told)
    {
        var template = new TemplateBuilder();
        var table = template.Table(template.Sheet("S"), "T");
        template.Column(table, "C");
        var profile = NarrowedReader.Of(from, to);
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build()));
        var changed = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc);
        var document = new DocumentSummary(
            DocumentId, AccessBuilder.ProjectId, "DOC-YEAR", DateTime.UnixEpoch, 1, new Dictionary<string, string>(),
            ModifiedAt: changed, ModifiedByDisplayName: "Editor", IncludedSheetCodes: ["S"], ApproverDisplayName: "Approver",
            PeriodKind: nameof(PeriodKind.Monthly));

        var row = Assert.Single(await DocumentSheetVisibility.ApplyAsync(
            access, profile, [document], Period, known: null, CancellationToken.None));

        Assert.Equal(told ? changed : (DateTime?)null, row.ModifiedAt);
        Assert.Equal(told ? "Editor" : null, row.ModifiedByDisplayName);
        Assert.Equal(told ? "Approver" : null, row.ApproverDisplayName);
    }

    /// <summary>
    /// The marks of the closed months of the year follow the months of the card, as the states of the months do; a mark names the month that
    /// caused it only when that is one of them. A list without a mark is not there at all.
    /// </summary>
    [Theory]
    [InlineData(202609, 202610, new[] { 202609 }, null)]
    [InlineData(202609, 202612, new[] { 202609 }, 202612)]
    [InlineData(202601, 202612, new[] { 202603, 202609 }, 202612)]
    [InlineData(202610, 202611, null, null)]
    public void The_marks_of_the_closed_months_follow_the_months_of_the_card(int from, int to, int[]? expected, int? cause)
    {
        var template = new TemplateBuilder();
        var table = template.Table(template.Sheet("S"), "T");
        template.Column(table, "C");
        var limits = DocumentReadScope.For(NarrowedReader.Of(from, to), AccessBuilder.ProjectId, template.Build());
        var name = new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "S" });
        InputClosedMark[] marks =
        [
            new InputClosedMark(202603, InputClosedMark.MonthKind, null),
            new InputClosedMark(202609, InputClosedMark.YearTotalKind, 202612),
        ];
        var document = new DocumentSummary(
            DocumentId, AccessBuilder.ProjectId, "DOC-YEAR", DateTime.UnixEpoch, 1, new Dictionary<string, string>(),
            Sheets: [new DocumentSheetState("S", name, "Draft") { InputClosedMarks = marks }, new DocumentSheetState("S#7", name, "Draft") { InputClosedMarks = marks }],
            IncludedSheetCodes: ["S"], PeriodKind: nameof(PeriodKind.Monthly),
            TemplateLayout: nameof(TemplateLayout.YearWithMonthColumns));

        var card = DocumentSheetVisibility.For(document, limits.InPeriod(new Ecr.Domain.ValueObjects.PeriodKey(from)), UserId);

        Assert.Equal(["S", "S#7"], card.Sheets!.Select(s => s.Code));
        Assert.All(card.Sheets!, sheet =>
        {
            Assert.Equal(expected, sheet.InputClosedMarks?.Select(m => m.PeriodKey));
            Assert.Equal(cause, sheet.InputClosedMarks?.SingleOrDefault(m => m.PeriodKey == 202609)?.CausePeriodKey);
        });
    }
}
