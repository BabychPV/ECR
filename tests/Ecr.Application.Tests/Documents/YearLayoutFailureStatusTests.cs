// tests/Ecr.Application.Tests/Documents/YearLayoutFailureStatusTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F46: in a document with the months in columns the calculation of October failed, and November was calculated after it. The state of the
/// document still names the failure. A reader with a hidden sheet is not told which months are out of date, so for him it is the only sign.
/// </summary>
public sealed class YearLayoutFailureStatusTests
{
    private const long DocumentId = 577_702;
    private const int UserId = 7;
    private const int October = 209910;
    private const int November = 209911;
    private const int YearVersion = 5;
    private const int HiddenSheet = 21;

    private static readonly DateTime Now = new(2099, 11, 27, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "sweep-A-4")]
    public async Task Failure_of_a_month_is_named_after_another_month_is_calculated()
        => Assert.Equal("job-oct", (await StatusAsync(October, hiddenSheet: false)).LastFailure?.JobId);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "sweep-A-4")]
    public async Task Reader_with_a_hidden_sheet_who_sees_no_other_sign_of_it_is_told_of_the_failure_of_another_month()
    {
        var status = await StatusAsync(November, hiddenSheet: true);

        Assert.Null(status.ResultsStale);
        Assert.Empty(status.StaleMonths);
        Assert.Equal("job-oct", status.LastFailure?.JobId);
    }

    private static async Task<DocumentCalcStatusDto> StatusAsync(int periodKey, bool hiddenSheet)
    {
        var rights = new AccessBuilder { UserId = UserId }
            .Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        var profile = (hiddenSheet ? rights.Deny(ResourceKind.Sheet, HiddenSheet) : rights).Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, TwoSheets()));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(YearVersion).Returns(true);
        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, Arg.Any<int?>(), periodKey, Arg.Any<CancellationToken>()).Returns(YearVersion);

        // As the database answers: November has the newest calculation of the year, and October has none after its failure.
        var failure = new RecalculationFailureFact("job-oct", Now.AddMinutes(-10), "ECR-CALC-0422", null, null, UserId, October);
        IReadOnlyList<RecalculationFailureFact> After(DateTime since) => since < failure.FailedAt ? [failure] : [];
        var store = Substitute.For<IDocumentCalcStatusStore>();
        store.ActiveAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<ActiveRecalculationFact>());
        store.ApprovedReadsChangedAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(Array.Empty<StaleMonthFact>());
        store.CalculatedAtAsync(
                DocumentId, AccessBuilder.ProjectId, Arg.Is<IReadOnlyCollection<int>>(p => p.Contains(November)), Arg.Any<CancellationToken>())
            .Returns(Now.AddMinutes(-5));
        store.LastFailuresAsync(DocumentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(c => After(c.ArgAt<DateTime>(1)));
        store.LastFailuresOfYearAsync(DocumentId, AccessBuilder.ProjectId, 2099, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(c => After(c.ArgAt<DateTime>(3)));

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessManyAsync(
                DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, CalculationFreshness>());
        var state = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<IDocumentStore>(),
            Substitute.For<IDocumentSheetCopyStore>()));

        return await new GetDocumentCalcStatusHandler(access, user, store, state, clock, layouts: layouts, timeline: timeline)
            .HandleAsync(DocumentId, periodKey, CancellationToken.None);
    }

    private static TemplateVersionSnapshot TwoSheets()
        => new(YearVersion, 0, [Sheet("SA", AccessBuilder.SheetId), Sheet("SB", HiddenSheet)], new Dictionary<int, ColumnDef>(),
            new Dictionary<(int, string), RowDef>());

    private static SheetDef Sheet(string code, int id)
    {
        var sheet = new SheetDef(YearVersion, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), id);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(sheet, id);
        return sheet;
    }
}
