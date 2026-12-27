// tests/Ecr.Application.Tests/Calculations/CalculationTriggerBatchTests.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ integ-calc-trigger-batch (AC-1, AC-R): пакетна постановка <see cref="CalculationTrigger.RequestManyAsync(IReadOnlyCollection{CalculationTarget}, CascadeOrigins, CancellationToken)"/> ставить РІВНО те
/// саме, що старий поштучний шлях (<see cref="OldPath"/> — копія коду з origin/main 99930f519 дослівно) для кожної пари пакета:
/// ті самі цілі, ті самі payload, і нічого понад. Дані — випадкові, але відтворювані (зерно — параметр теорії): стан періоду
/// (немає, Scheduled, Open, Grace, Closed), вікно проєкту, архів, склад, копії аркушів і стани аркушів (немає, чернетка, подано,
/// затверджено) — усі гілки правила, зокрема B79 (затверджено все — задачі немає).
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНИЙ ДОКАЗ (локально, не комітити): у <c>CalculationTrigger.RequestManyAsync</c> прибрати
/// <c>open.RemoveAll(t =&gt; archived.Contains(...))</c>, або перевірку вікна, або <c>AllApproved</c> → теорія червона (зайві цілі).
/// Без SQL: CI-job «test».
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Card", "integ-calc-trigger-batch")]
public sealed partial class CalculationTriggerBatchTests
{
    private static readonly int[] PeriodKeys = [202601, 202602, 202603];
    private static readonly int[] ExtraSheet = [12];

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    [InlineData(1918)]
    [InlineData(20261219)]
    public async Task Пакет_ставить_рівно_те_саме_що_старий_поштучний_шлях(int seed)
    {
        var world = World.Random(seed, documents: 60);
        var targets = world.Targets(seed);

        var oldQueued = new List<string>();
        var oldTrigger = new OldPath(world.Jobs(oldQueued), world.Periods(), world.Workflow(), world.Documents(), world.Copies());
        foreach (var target in targets)
        {
            await oldTrigger.RequestAsync(target.DocumentId, target.PeriodKey, CancellationToken.None);
        }

        var newQueued = new List<string>();
        var trigger = new CalculationTrigger(
            world.Jobs(newQueued), world.Periods(), world.Workflow(), world.Documents(), world.Copies());
        var result = await trigger.RequestManyAsync(targets, CascadeOrigins.System, CancellationToken.None);

        // Повтори пари в пакеті черга злила б в одну задачу — порівнюємо множини постановок.
        Assert.NotEmpty(oldQueued);
        Assert.Equal(oldQueued.Distinct().Order(StringComparer.Ordinal), newQueued.Order(StringComparer.Ordinal));
        Assert.Equal(newQueued.Count, result.Count);

        // І пропуски є: правило справді відсіює (інакше рівність нічого не доводить).
        Assert.True(oldQueued.Distinct().Count() < targets.Distinct().Count(), "усі пари поставлено — дані не покривають відмов");
    }

    /// <summary>
    /// integ-recalc-queue: what caused the recalculation reaches the job, queued as one batch or one by one. Without the mark of a
    /// changed setting a chain that has read the old one could close the job.
    /// </summary>
    /// <remarks>MUTATION: either branch of <c>RequestManyAsync</c> does not pass <c>origins</c> - red (its row).</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_setting_reaches_every_job_of_the_batch(bool inBatch)
    {
        var world = new World();
        world.Add(1, 202601, PeriodState.Open, included: [10]);
        world.Add(2, 202601, PeriodState.Open, included: [10]);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueuesInBatch.Returns(inBatch);
        jobs.EnqueueCoalescedManyAsync<IRecalculationJob>(default!, default).ReturnsForAnyArgs(
            Task.FromResult<IReadOnlyList<string>>(["a", "b"]));
        jobs.EnqueueCoalescedAsync<IRecalculationJob>(default!, default!, default).ReturnsForAnyArgs("a");
        var trigger = new CalculationTrigger(jobs, world.Periods(), world.Workflow(), world.Documents(), world.Copies());

        await trigger.RequestManyAsync(
            [new CalculationTarget(1, new PeriodKey(202601)), new CalculationTarget(2, new PeriodKey(202601))],
            CascadeOrigins.SettingsChanged, CancellationToken.None);

        var sent = string.Join('\n', jobs.ReceivedCalls().SelectMany(c => c.GetArguments())
            .Where(argument => argument is not null and not CancellationToken)
            .Select(argument => System.Text.Json.JsonSerializer.Serialize(argument, Fields)));
        Assert.Equal(2, sent.Split("\"SettingsChanged\":true").Length - 1);
    }

    private static readonly System.Text.Json.JsonSerializerOptions Fields = new() { IncludeFields = true };

    /// <summary>
    /// ⛔ B79 (правило людини: погоджені місяці не перераховуються): документ, де затверджено кожен аркуш складу й кожну копію,
    /// у пакеті задачі не отримує; сусід із одною незатвердженою копією — отримує.
    /// </summary>
    [Fact]
    [Trait("Finding", "B79")]
    public async Task Затверджений_місяць_у_пакеті_не_ставиться()
    {
        var world = new World();
        var approved = world.Add(1, 202601, PeriodState.Open, included: [10, 11], copies: [(10, 501)]);
        approved.Sheets.AddRange([Sheet(1, 10, null, approve: true), Sheet(1, 11, null, approve: true), Sheet(1, 10, 501, approve: true)]);
        var copyOpen = world.Add(2, 202601, PeriodState.Open, included: [10], copies: [(10, 502)]);
        copyOpen.Sheets.AddRange([Sheet(2, 10, null, approve: true), Sheet(2, 10, 502, approve: false)]);

        var queued = new List<string>();
        var trigger = new CalculationTrigger(world.Jobs(queued), world.Periods(), world.Workflow(), world.Documents(), world.Copies());
        var result = await trigger.RequestManyAsync(
            [new CalculationTarget(1, new PeriodKey(202601)), new CalculationTarget(2, new PeriodKey(202601))], CascadeOrigins.System, CancellationToken.None);

        var only = Assert.Single(result);
        Assert.Equal(new CalculationTarget(2, new PeriodKey(202601)), only.Key);
        Assert.Equal(CalculationTrigger.AutoTargetOf(2, new PeriodKey(202601)), Assert.Single(queued).Split('|')[0]);
    }

    /// <summary>✎ Порожній пакет і пакет, де все відсіяв стан періоду, — нуль звернень далі стану.</summary>
    [Fact]
    public async Task Закриті_періоди_не_читають_архів_склад_і_аркуші()
    {
        var world = new World();
        world.Add(1, 202601, PeriodState.Scheduled);
        world.Add(2, 202601, null);
        var periods = world.Periods();
        var workflow = world.Workflow();
        var documents = world.Documents();

        var trigger = new CalculationTrigger(world.Jobs([]), periods, workflow, documents, world.Copies());
        Assert.Empty(await trigger.RequestManyAsync([], CascadeOrigins.System, CancellationToken.None));
        Assert.Empty(await trigger.RequestManyAsync(
            [new CalculationTarget(1, new PeriodKey(202601)), new CalculationTarget(2, new PeriodKey(202601))], CascadeOrigins.System, CancellationToken.None));

        await periods.DidNotReceiveWithAnyArgs().DocumentsWithArchivedProjectAsync(default!, default);
        await workflow.DidNotReceiveWithAnyArgs().GetSheetsOfDocumentsAsync(default!, default, default);
        await documents.DidNotReceiveWithAnyArgs().GetIncludedSheetIdsOfDocumentsAsync(default!, default);
    }

    /// <summary>
    /// Row changes of a version migration (#1449): one job per document and set of months of a year, not one per month. A document
    /// with one changed month keeps its usual job; months that may not be recalculated are not in the set.
    /// </summary>
    [Fact]
    public async Task Row_changes_of_many_months_queue_one_job_per_document()
    {
        var world = new World();
        foreach (var month in PeriodKeys)
        {
            world.Add(1, month, PeriodState.Open);
        }

        world.Add(2, 202601, PeriodState.Open);
        world.Add(2, 202602, PeriodState.Open);
        world.Add(2, 202603, PeriodState.Scheduled);
        world.Add(3, 202602, PeriodState.Open);
        var queued = new List<string>();
        var jobs = world.Jobs(queued);
        jobs.MergesCascadePeriods.Returns(true);
        jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(ci =>
            {
                using var payload = JsonDocument.Parse(JsonSerializer.Serialize(ci.ArgAt<object?>(1), JsonSerializerOptions.Web));
                queued.Add($"{ci.ArgAt<string>(0)}|{payload.RootElement.GetProperty("cascadePeriods").GetRawText()}");
                return Task.FromResult("job");
            });
        var trigger = new CalculationTrigger(jobs, world.Periods(), world.Workflow(), world.Documents(), world.Copies());

        await MigrationRecalculation.EnqueueRowChangesAsync(
            jobs, trigger, NullLogger.Instance, projectId: 7,
            [.. from d in new long[] { 1, 2, 3 } from m in PeriodKeys where d != 3 || m == 202602 select new CalculationTarget(d, new PeriodKey(m))],
            CancellationToken.None);

        Assert.Equal(
            [
                $"{CalculationTrigger.SourceCascadeTargetOf(1, 2026)}|[202601,202602,202603]",
                $"{CalculationTrigger.SourceCascadeTargetOf(2, 2026)}|[202601,202602]",
                CalculationTrigger.AutoTargetOf(3, new PeriodKey(202602)),
            ],
            queued.Select(q => q.Contains("-auto|", StringComparison.Ordinal) ? q.Split('|')[0] : q).Order(StringComparer.Ordinal));
    }

    private static ApprovalState Sheet(long documentId, int sheetDefId, long? copyId, bool approve, int periodKey = 202601)
    {
        var state = new ApprovalState(documentId, sheetDefId, periodKey, copyId);
        state.Submit(userId: 5, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        if (approve)
        {
            state.Approve(userId: 6, new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        }

        return state;
    }
}
