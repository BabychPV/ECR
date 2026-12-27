// tests/Ecr.Application.Tests/Documents/ApprovedMonthCauseTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>F12: which methodology has another version since the approval is told only to a reader who may see methodologies.</summary>
/// <remarks>Mutations: no check of the right in the handler - red without it; the cause dropped in <c>DocumentStaleMonths</c> - red with it.</remarks>
public sealed class ApprovedMonthCauseTests
{
    private const long DocumentId = 577_812;
    private const int UserId = 7;
    private const int March = 209903;

    private static readonly DateTime Now = new(2099, 4, 27, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "approved-mark-names-version")]
    public async Task The_changed_versions_are_told_only_with_the_right_to_see_methodologies(bool seesMethodologies)
    {
        var month = Assert.Single((await StatusAsync(seesMethodologies)).StaleMonths);

        Assert.Equal((March, false), (month.PeriodKey, month.Recalculable));
        if (!seesMethodologies)
        {
            Assert.Null(month.Cause);
            return;
        }

        Assert.NotNull(month.Cause);
        Assert.Equal((true, 6), (month.Cause.DataChanged, month.Cause.VersionCount));
        var version = Assert.Single(month.Cause.Versions);
        Assert.Equal(("GAS", "1.0", "2.0", Now), (version.Code, version.ApprovedVersion, version.Version, version.PublishedAt));
    }

    private static async Task<DocumentCalcStatusDto> StatusAsync(bool seesMethodologies)
    {
        var rights = new AccessBuilder { UserId = UserId }
            .Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        var profile = (seesMethodologies ? rights.Permission("Calculation.View") : rights).Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);

        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Gas" });
        var cause = new ApprovedReadsCause(true, [new ApprovedVersionChange(3, "GAS", name, "1.0", "2.0", Now)], 6);
        var store = Substitute.For<IDocumentCalcStatusStore>();
        store.ActiveAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<ActiveRecalculationFact>());
        store.LastFailuresAsync(DocumentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<RecalculationFailureFact>());
        store.ApprovedReadsChangedAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(new[] { new StaleMonthFact(March, Now, cause) });

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessManyAsync(
                DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, CalculationFreshness>());
        // One month is asked by the single question (F156).
        methodologies.GetCalculationFreshnessAsync(
                DocumentId, Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        var periods = Substitute.For<IPeriodStore>();
        periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(RecalculationWindowState.Open);
        periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PeriodState?> { [March] = PeriodState.Open });
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsForPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<ApprovalState>>());
        var state = new SheetMonthState(methodologies, new DocumentStaleMonths(
            periods, workflow, Substitute.For<IDocumentStore>(), Substitute.For<IDocumentSheetCopyStore>()));

        return await new GetDocumentCalcStatusHandler(access, user, store, state, clock).HandleAsync(DocumentId, March, CancellationToken.None);
    }
}
