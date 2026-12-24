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
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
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
}
