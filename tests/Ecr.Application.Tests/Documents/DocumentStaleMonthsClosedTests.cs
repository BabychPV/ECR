// tests/Ecr.Application.Tests/Documents/DocumentStaleMonthsClosedTests.cs
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ access-med AC-2 (M2): правка адміністратора в ЗАКРИТОМУ місяці не лишає розрахунок застарілим мовчки — автоперерахунок
/// (<c>CalculationTrigger.WritableAsync</c>) закритий період не ставить, тож застарілість показує чип: місяць у переліку з причиною
/// <c>closed</c> і без «перерахується»; ручне «Перерахувати» адміністратора обходить закритий період зі слідом
/// (<c>RecalculateDocumentHandler</c>, AC-45).
/// </summary>
/// <remarks>Мутація (локально): у <c>DocumentStaleMonths.LockedReason</c> прибрати гілку <c>Closed</c> — червоніє.</remarks>
public sealed class DocumentStaleMonthsClosedTests
{
    private const long DocumentId = 902_001;
    private const int ProjectId = 1;
    private const int Closed = 202601;
    private const int Open = 202602;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "access-med")]
    public async Task Застарілий_закритий_місяць_у_переліку_з_причиною_закритий_а_відкритий_перерахується()
    {
        var store = Substitute.For<IDocumentCalcStatusStore>();
        store.StaleMonthsAsync(DocumentId, ProjectId, Closed, Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([new StaleMonthFact(Closed, DateTime.UnixEpoch), new StaleMonthFact(Open, DateTime.UnixEpoch)]);
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PeriodState?> { [Closed] = PeriodState.Closed, [Open] = PeriodState.Open });
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsForPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>());

        var months = await new DocumentStaleMonths(
                store, periods, workflow, Substitute.For<IDocumentStore>(), Substitute.For<IDocumentSheetCopyStore>())
            .ClassifyAsync(DocumentId, ProjectId, Closed, year: null, CancellationToken.None);

        var closed = Assert.Single(months, m => m.PeriodKey == Closed);
        Assert.False(closed.Recalculable);
        Assert.Equal(CalcLockedReasons.Closed, closed.LockedReason);
        Assert.True(Assert.Single(months, m => m.PeriodKey == Open).Recalculable);
    }
}