// tests/Ecr.Application.Tests/Documents/SheetMonthStateTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE: <see cref="SheetMonthState"/> — одна функція свіжості (AC-1), збережена перевірка як кеш (AC-2),
/// інваріант «правку дозволено ⇒ перерахунок дозволено» (AC-3).
/// </summary>
/// <remarks>
/// Мутації (локально, не комітити): (1) <c>SheetMonthState.Classify</c> — «закритий ⇒ свіжо» (перевірка стану) — червоний
/// <c>AC1_закритий_місяць_зі_свіжою_правкою_застарілий</c>; (2) <c>ValidationCache</c> без <c>CalculatedAt</c> — червоний
/// <c>AC2_перевірка_старша_за_прогін_застаріла</c>; (3) <c>Reconcile</c> лишає збережене «застаріло» — червоний
/// <c>AC2_збережене_застаріло_замінює_жива_свіжість</c>. ✎ recalc-window (рішення людини 12.12): <c>PermitsAfterEdit</c>
/// прибрано — AC-3 тримає саме правило <c>Check</c> (вікно проєкту).
/// </remarks>
public sealed class SheetMonthStateTests
{
    private const long DocumentId = 1_204_001;
    private const int Month = 202601;
    private static readonly DateTime RunStart = new(2026, 12, 4, 13, 4, 7, DateTimeKind.Utc);
    private static readonly DateTime RunEnd = RunStart.AddMinutes(1);
    private static readonly DateTime Edit = new(2026, 12, 4, 13, 18, 35, DateTimeKind.Utc);

    /// <remarks>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий місяць «не перерахувати» (причина
    /// <c>closed</c>) — лише ПОЗА вікном проєкту (<paramref name="windowEnded"/>); у вікні він перераховується без обходу.
    /// </remarks>
    [Theory]
    [InlineData(PeriodState.Open, false, false, true, null)]
    [InlineData(PeriodState.Closed, false, true, false, CalcLockedReasons.Closed)]
    [InlineData(PeriodState.Closed, true, true, true, null)]
    [InlineData(PeriodState.Closed, false, false, true, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task AC1_закритий_місяць_зі_свіжою_правкою_застарілий(
        PeriodState state, bool bypassClosed, bool windowEnded, bool recalculable, string? reason)
    {
        var verdict = Assert.Single(await State(state, new CalculationFreshness(RunEnd, Edit), windowEnded)
            .GetAsync(DocumentId, [Month], tableDefIds: null, bypassClosed, CancellationToken.None));

        Assert.Equal(SheetMonthFreshness.Stale, verdict.Freshness);
        Assert.Equal(recalculable, verdict.Recalculable);
        Assert.Equal(reason, verdict.LockedReason);
        Assert.Equal(Edit, verdict.InputsChangedAt);
    }

    [Theory]
    [InlineData(true, SheetMonthFreshness.Fresh)]
    [InlineData(false, SheetMonthFreshness.NoRun)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task AC1_без_правки_після_прогону_свіжо_або_немає_прогону(bool run, SheetMonthFreshness expected)
    {
        var verdict = Assert.Single(await State(PeriodState.Closed, new CalculationFreshness(run ? RunEnd : null, null), windowEnded: true)
            .GetAsync(DocumentId, [Month], tableDefIds: null, bypassClosed: false, CancellationToken.None));

        Assert.Equal(expected, verdict.Freshness);
        Assert.False(verdict.Recalculable);
        Assert.Null(verdict.LockedReason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public void AC2_перевірка_старша_за_прогін_застаріла()
    {
        Assert.True(SheetMonthState.ValidationCache(RunStart.AddMinutes(-5), new CalculationFreshness(RunEnd, null)).Outdated);
        Assert.True(SheetMonthState.ValidationCache(RunEnd.AddMinutes(1), new CalculationFreshness(RunEnd, Edit)).Outdated);
        Assert.False(SheetMonthState.ValidationCache(RunEnd.AddMinutes(1), new CalculationFreshness(RunEnd, null)).Outdated);
        Assert.False(SheetMonthState.ValidationCache(RunEnd, new CalculationFreshness(null, null)).Outdated);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public void AC2_збережене_застаріло_замінює_жива_свіжість()
    {
        var rule = new ValidationMessage(ValidationSeverity.Error, "R1", "rule", 11, "r", "c", BlocksSave: true);
        var storedStale = StaleMessage(11);
        var storedNote = SheetMonthState.OutdatedNote(new ValidationCacheState(RunStart, RunEnd));

        // Живе «свіжо»: збережене «застаріло» й стара позначка зникають, правило лишається.
        var fresh = SheetMonthState.Reconcile([rule, storedStale, storedNote], [], new ValidationCacheState(Edit, RunEnd));
        Assert.Equal([rule], fresh);

        // Живе «застаріло» після перевірки: зауваження з живої свіжості + позначка «перевірка застаріла».
        var live = StaleMessage(12);
        var stale = SheetMonthState.Reconcile([rule], [live], new ValidationCacheState(RunEnd, Edit));
        Assert.Equal(3, stale.Count);
        Assert.Contains(live, stale);
        Assert.Contains(stale, SheetMonthState.IsOutdatedNote);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public void AC2_позначка_застарілої_перевірки_видима_кожному()
    {
        var note = SheetMonthState.OutdatedNote(new ValidationCacheState(RunStart, Edit));
        Assert.True(SheetMonthState.IsOutdatedNote(note));
        Assert.Equal(ValidationSeverity.Info, note.Severity);
        Assert.Equal(SheetMonthState.OutdatedMessageKey, note.MessageKey);
    }

    /// <summary>
    /// ✎ огляд MED-3 (b30): момент зміни входів рахується по ВСЬОМУ документу — звуженому читачеві «перевірка застаріла» без
    /// нього. Мутація (локально): у <c>OutdatedNote</c> ігнорувати <c>revealChangedAt</c> — червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public void MED3_звуженому_читачеві_без_моменту_зміни_входів()
    {
        var cache = new ValidationCacheState(RunEnd, Edit);
        var narrowed = Assert.Single(SheetMonthState.Reconcile([], [], cache, revealChangedAt: false));
        Assert.True(SheetMonthState.IsOutdatedNote(narrowed));
        Assert.Equal(string.Empty, narrowed.Params!["changedAt"]);

        var full = Assert.Single(SheetMonthState.Reconcile([], [], cache, revealChangedAt: true));
        Assert.StartsWith("2026-12-04T13:18:35", full.Params!["changedAt"], StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1): <c>PermitsAfterEdit</c> прибрано — місяць,
    /// закритий для вводу, перераховується, доки відкрите вікно проєкту, і без правки в ньому. Інваріант AC-3 («правку
    /// дозволено ⇒ перерахунок дозволено») тримає саме правило: поза вікном відмовляє лише ЗАКРИТИЙ місяць, а місяць, у
    /// який ввід відкрито (повторне відкриття, виняток документа), рахується й там.
    /// Мутація (локально): у <c>Check</c> відмовляти за самим <c>Closed</c> — червоний рядок «закритий у вікні».
    /// </summary>
    [Theory]
    [InlineData(RecalculationWindowState.Open, PeriodState.Open, RecalculationWriteDenial.None)]
    [InlineData(RecalculationWindowState.Open, PeriodState.Grace, RecalculationWriteDenial.None)]
    [InlineData(RecalculationWindowState.Open, PeriodState.Closed, RecalculationWriteDenial.None)]
    [InlineData(RecalculationWindowState.Ended, PeriodState.Closed, RecalculationWriteDenial.WindowClosed)]
    [InlineData(RecalculationWindowState.Ended, PeriodState.Grace, RecalculationWriteDenial.None)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public void Перерахунок_відмовляє_лише_закритому_місяцю_поза_вікном_проєкту(
        RecalculationWindowState window, PeriodState state, RecalculationWriteDenial expected)
        => Assert.Equal(expected, RecalculationWritePolicy.Check(window, state, hasSubmittedSheets: false));

    private static ValidationMessage StaleMessage(int tableDefId)
        => new(ValidationSeverity.Error, "ECR-SUB-4221", "stale", tableDefId, null, null, BlocksSave: false,
            MessageKey: SubmitBlockChecks.StaleMethodologyMessageKey, Params: new Dictionary<string, string>());

    private static SheetMonthState State(PeriodState state, CalculationFreshness freshness, bool windowEnded = false)
    {
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Month, null, Arg.Any<CancellationToken>()).Returns(freshness);
        var periods = Substitute.For<IPeriodStore>();
        periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(windowEnded ? RecalculationWindowState.Ended : RecalculationWindowState.Open);
        periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PeriodState?> { [Month] = state });
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsForPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>());
        return new SheetMonthState(methodologies, new DocumentStaleMonths(
            periods, workflow, Substitute.For<IDocumentStore>(), Substitute.For<IDocumentSheetCopyStore>()));
    }
}
