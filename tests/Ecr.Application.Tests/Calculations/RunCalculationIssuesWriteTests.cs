// tests/Ecr.Application.Tests/Calculations/RunCalculationIssuesWriteTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// AN-69: завершення прогону замінює проблеми розрахунку в транзакції перемикання; прогін, відмовлений як старіший
/// (<c>Superseded</c>), нічого не замінює.
/// </summary>
/// <remarks>Мутація: прибрати умову <c>!superseded.Any(...)</c> в <c>RunCalculationHandler.SwitchAsync</c> - червоніє другий тест.</remarks>
public sealed class RunCalculationIssuesWriteTests
{
    private const long RunId = 55;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Актуальний_прогін_передає_сховищу_перераховані_таблиці_і_рядки_без_правила()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10, 11]);
        profile.RecordUnmatched([new UnmatchedRow(10, 2, "R2", 900, 7)]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Is<IReadOnlyCollection<long>>(t => t.Order().SequenceEqual(new long[] { 10, 11 })),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i => i.Single().RowKey == "R2" && i.Single().MethodologyId == 7),
            Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// ✎ 10.11 (doc 95): рядок, відхилений правилом категорії, раніше лишав лише повідомлення задачі — панель казала
    /// «none» без причини. Мутація: прибрати додавання <c>profile.RejectedRows</c> у <c>SwitchAsync</c> — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відхилений_правилом_категорії_рядок_стає_проблемою_свого_виду_з_методологією()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        profile.RecordRejected([new RejectedRow(10, 1, "R1", 900, 2), new RejectedRow(10, 1, "R1", 900, 2)]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i =>
                i.Count == 1
                && i.Single().RowKey == "R1"
                && i.Single().RowNumber == 1
                && i.Single().MethodologyId == 2
                && i.Single().Kind == ICalculationIssueStore.CategoryRuleRejected),
            Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// AN-164 (doc 96, LTD-A41): рядок, закритий правилом, але без жодного значення через відсутні аргументи формул, був
    /// тихим нулем. Мутація: прибрати додавання <c>profile.MissingInputRows</c> у <c>SwitchAsync</c> — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядок_без_входів_формул_стає_проблемою_MissingInputs()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        profile.RecordMissingInputs([new RejectedRow(10, 3, "R3", 900, 41), new RejectedRow(10, 3, "R3", 900, 41)]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i =>
                i.Count == 1
                && i.Single().RowKey == "R3"
                && i.Single().RowNumber == 3
                && i.Single().MethodologyId == 41
                && i.Single().Kind == ICalculationIssueStore.MissingInputs),
            Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// B66 (doc 96: 64 <c>#VALUE</c>, 0 проблем): помилка кроку методики — ОДНА проблема StepError на рядок з першим кроком,
    /// кодом і кількістю. Мутація: прибрати додавання <c>profile.StepErrorRows</c> у <c>SwitchAsync</c> — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Помилка_кроку_стає_однією_проблемою_StepError_на_рядок()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        var row = new RejectedRow(10, 4, "R4", 900, 41);
        profile.RecordStepErrors([new StepErrorRow(row, "Total", "#VALUE", 2), new StepErrorRow(row, "Total", "#VALUE", 2)]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i =>
                i.Count == 1
                && i.Single() == new CalculationIssueInput(
                    10, 4, "R4", 41, ICalculationIssueStore.StepError, "Total", "#VALUE", 2)),
            Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// B66 (рішення координатора 13.11): рядки, відсіяні фільтром активності (D-425), — ОДИН підсумок на таблицю з
    /// кількістю, а не проблема на рядок. Мутація: прибрати додавання <c>profile.InactiveTables</c> у <c>SwitchAsync</c>
    /// (або <c>AffectedCount</c>) — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відсіяні_фільтром_активності_рядки_стають_одним_підсумком_RowInactive_на_таблицю()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10, 11]);
        profile.RecordInactive(
            [new InactiveRowsSummary(10, 2, "R2", 17, 900, 41), new InactiveRowsSummary(11, 1, "R1", 3, 900, 41)]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i =>
                i.Count == 2
                && i.All(x => x.Kind == ICalculationIssueStore.RowInactive)
                && i.Single(x => x.TableInstanceId == 10).AffectedCount == 17
                && i.Single(x => x.TableInstanceId == 10).RowKey == "R2"
                && i.Single(x => x.TableInstanceId == 11).AffectedCount == 3),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відмовлений_як_старіший_прогін_не_замінює_проблеми()
    {
        var (handler, issues) = Arrange(supersededSelf: true);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.DidNotReceiveWithAnyArgs().ReplaceAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task A_held_result_of_the_year_becomes_one_entry_per_column_with_its_months()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        profile.RecordHeldYearColumns([new HeldYearColumn(10, 7, "Z2", string.Empty, 1, [12]), new HeldYearColumn(10, 7, "Z1", "R1", 4, [1, 3])]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        CalculationIssueInput[] expected =
        [
            new(10, 0, "R1", 7, ICalculationIssueStore.YearResultHeld, "Z1", "101000000000", 4),
            new(10, 0, "Z2", 7, ICalculationIssueStore.YearResultHeld, "Z2", "000000000001", 1),
        ];
        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i => i.SequenceEqual(expected)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_wrong_gas_composition_becomes_an_entry_with_its_sum()
    {
        var (handler, issues) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        profile.RecordCompositionReads(
            Enumerable.Range(1, CompositionRead.MaxNamedPerTable + 2)
                .Select(n => new CompositionRead(new RejectedRow(10, n, "R" + n, 900, 7), 100 + n, 95.5m)));

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await issues.Received(1).ReplaceAsync(
            RunId,
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<IReadOnlyCollection<CalculationIssueInput>>(i =>
                i.Count == CompositionRead.MaxNamedPerTable + 1
                && i.First() == new CalculationIssueInput(10, 1, "R1", 7, ICalculationIssueStore.CompositionSum, "101", "95.5", 1)
                && i.Last() == new CalculationIssueInput(10, 21, "R21", 7, ICalculationIssueStore.CompositionSum, "*", null, 2)),
            Arg.Any<CancellationToken>());
    }

    private static (RunCalculationHandler Handler, ICalculationIssueStore Issues) Arrange(bool supersededSelf)
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.SwitchCurrentRunAsync(RunId, Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns(supersededSelf ? [new SupersededRun(RunId, 202601, 900)] : []);

        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
           .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));

        var issues = Substitute.For<ICalculationIssueStore>();
        var handler = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), results,
            Substitute.For<IBackgroundJobScheduler>(), uow, Substitute.For<IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(), Substitute.For<IClock>(),
            issues: issues);

        return (handler, issues);
    }
}
