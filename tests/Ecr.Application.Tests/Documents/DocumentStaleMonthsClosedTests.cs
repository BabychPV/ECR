// tests/Ecr.Application.Tests/Documents/DocumentStaleMonthsClosedTests.cs
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ access-med AC-2 (M2): застарілий ЗАКРИТИЙ місяць — у переліку з причиною <c>closed</c> і без «перерахується»; відкритий
/// перераховується. ✎ P-1204-ISSUES-ONE-SOURCE: адміністратор усього (обхід закриття, AC-45) закритий місяць перераховує.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>DocumentStaleMonths.LockedReason</c> прибрати гілку <c>Closed</c> — червоніє перший; у
/// <c>DocumentStaleMonths.Effective</c> ігнорувати <c>bypassClosed</c> — червоніє другий.
/// </remarks>
public sealed class DocumentStaleMonthsClosedTests
{
    private const long DocumentId = 902_001;
    private const int Closed = 202601;
    private const int Open = 202602;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "access-med")]
    public async Task Застарілий_закритий_місяць_поза_вікном_у_переліку_з_причиною_закритий_а_відкритий_перерахується()
    {
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий період відмовляє лише ПОЗА вікном проєкту.
        var months = await Classifier(windowEnded: true).ClassifyAsync(DocumentId, Stale, bypassClosed: false, CancellationToken.None);

        var closed = Assert.Single(months, m => m.PeriodKey == Closed);
        Assert.False(closed.Recalculable);
        Assert.Equal(CalcLockedReasons.Closed, closed.LockedReason);
        Assert.True(Assert.Single(months, m => m.PeriodKey == Open).Recalculable);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task Адміністратор_усього_закритий_місяць_перераховує()
    {
        var months = await Classifier(windowEnded: true).ClassifyAsync(DocumentId, Stale, bypassClosed: true, CancellationToken.None);

        var closed = Assert.Single(months, m => m.PeriodKey == Closed);
        Assert.True(closed.Recalculable);
        Assert.Null(closed.LockedReason);
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 9): застарілий місяць, закритий для вводу, у
    /// відкритому вікні проєкту — «можна перерахувати», без причини блокування і без обходу адміністратора.
    /// </summary>
    /// <remarks>Мутація (локально): <c>DocumentStaleMonths.Writable</c> без вікна (закритий ⇒ ні) — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Застарілий_закритий_для_вводу_місяць_у_вікні_проєкту_перераховується()
    {
        var months = await Classifier().ClassifyAsync(DocumentId, Stale, bypassClosed: false, CancellationToken.None);

        var closed = Assert.Single(months, m => m.PeriodKey == Closed);
        Assert.True(closed.Recalculable);
        Assert.Null(closed.LockedReason);
    }

    private static IReadOnlyList<StaleMonthFact> Stale =>
        [new StaleMonthFact(Closed, DateTime.UnixEpoch), new StaleMonthFact(Open, DateTime.UnixEpoch)];

    private static DocumentStaleMonths Classifier(bool windowEnded = false)
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(windowEnded
                ? Ecr.Application.Calculations.RecalculationWindowState.Ended
                : Ecr.Application.Calculations.RecalculationWindowState.Open);
        periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PeriodState?> { [Closed] = PeriodState.Closed, [Open] = PeriodState.Open });
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsForPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>());
        return new DocumentStaleMonths(periods, workflow, Substitute.For<IDocumentStore>(), Substitute.For<IDocumentSheetCopyStore>());
    }
}
