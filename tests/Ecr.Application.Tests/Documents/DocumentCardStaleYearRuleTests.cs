// tests/Ecr.Application.Tests/Documents/DocumentCardStaleYearRuleTests.cs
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
/// ✎ D-577 (огляд L3): «застаріло» картки для річної розкладки рахується за РОКОМ лише коли річна розкладка — у версії
/// ПЕРІОДУ (шкала версій проєкту), а не в чинній версії документа (документ, що перейшов на нову версію, у старих періодах
/// лишається на старій розкладці). ✎ P-1204-ISSUES-ONE-SOURCE: місяці — зі свіжості <see cref="SheetMonthState"/> (12 місяців
/// року або лише місяць запиту).
/// </summary>
/// <remarks>Мутація (локально): повернути правило за <c>result.TemplateLayout</c> — червоні обидва рядки.</remarks>
public sealed class DocumentCardStaleYearRuleTests
{
    private const long DocumentId = 577_301;
    private const int UserId = 7;
    private const int Period = 202609;

    [Theory]
    [InlineData(true, nameof(TemplateLayout.PerMonthCopies), 12)]
    [InlineData(false, nameof(TemplateLayout.YearWithMonthColumns), 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-577")]
    public async Task Рік_картки_за_версією_періоду(bool periodVersionIsYear, string currentLayout, int expectedMonths)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = UserId }
            .Permission("Document.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(
                DocumentId, AccessBuilder.ProjectId, "DOC-L3", DateTime.UnixEpoch, 1, new Dictionary<string, string>(),
                ResultsStale: true, PeriodKind: nameof(PeriodKind.Monthly), TemplateLayout: currentLayout));

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Arg.Any<int>(), Arg.Is<IReadOnlyCollection<int>?>(x => x == null), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        methodologies.GetCalculationFreshnessManyAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Is<IReadOnlyCollection<int>?>(x => x == null), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, CalculationFreshness>());
        var stale = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), documents, Substitute.For<IDocumentSheetCopyStore>()));

        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(41).Returns(periodVersionIsYear);
        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, null, Period, Arg.Any<CancellationToken>()).Returns(41);

        var card = await new GetDocumentHandler(documents, access, user, staleMonths: stale, layouts: layouts, timeline: timeline)
            .HandleAsync(DocumentId, Period, CancellationToken.None);

        Assert.NotNull(card);
        Assert.False(card.ResultsStale);

        // perf-doc-card: the staleness is worked out once, by the state of the months; the store does not do it as well.
        await documents.DidNotReceive().FindAsync(Arg.Any<long>(), Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>());
        if (expectedMonths == 12)
        {
            await methodologies.Received(1).GetCalculationFreshnessManyAsync(
                DocumentId, Arg.Is<IReadOnlyCollection<int>>(k => k.Count == 12 && k.Contains(202601) && k.Contains(202612)), Arg.Is<IReadOnlyCollection<int>?>(x => x == null),
                Arg.Any<CancellationToken>());
        }
        else
        {
            await methodologies.Received(1).GetCalculationFreshnessAsync(DocumentId, Period, null, Arg.Any<CancellationToken>());
            await methodologies.DidNotReceive().GetCalculationFreshnessManyAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>());
        }
    }
}
