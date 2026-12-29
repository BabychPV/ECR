// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.cs
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-603 крок 4: синк прив'язок комірок до PI (<c>MaterializeCollectedDataJob.CellBindings</c>) — власне вікно комірки,
/// значення PI в <c>ext.CellSourceValue</c> завжди, ручне значення не перезаписується, сусідній період за вікном, сталий
/// набір звернень до бази незалежно від кількості документів.
/// </summary>
/// <remarks>
/// ⚠ Пояс проєкту будівника — <c>Asia/Atyrau</c> (+05:00 без переходів): місцева північ 1 січня 2026 = 2025-12-31 19:00 UTC.
/// Точки — щогодинні, тож сума за вікно = годин у вікні × значення точки.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class MaterializeCellBindingTests(SqlServerFixture sql)
{
    private static readonly DateTime AfterAll = new(2027, 3, 15, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Місцева північ 1 січня 2026 (Asia/Atyrau) в UTC.</summary>
    private static readonly DateTime Local2026 = new(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);

    /// <summary>Шлях 26-го попереднього місяця 00:00 — 26-го місяця колонки 00:00 (кінець виключно).</summary>
    private static CellWindowSpec Shifted => CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0);

    /// <remarks>
    /// Точки 2025 року — по 1, 2026 — по 2. M1 «26.12–26.01» = 6 діб × 24 × 1 + 25 діб × 24 × 2 = 1344 (календарний
    /// січень дав би 1488); M3 «26.02–26.03» = 28 діб × 48 = 1344 (березень — 1488); M4 календарний = 30 × 48 = 1440.
    /// ⛔ МУТАЦІЇ: (а) <c>CellWindowRule.Resolve(…, null, …)</c> замість вікна прив'язки → M1/M3 = 1488;
    /// (б) читання точок на вікно замість спільного (<c>LoadInsideAsync</c> у циклі вікон) → <c>SELECT ext.RawDataPoint</c> = 3;
    /// (в) <c>Slice</c> бере кінець включно → M4 = 1442.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Календарне_зсунуте_і_через_рік_вікна_згортаються_одним_читанням_тега()
    {
        var stand = await YearlyStandAsync(documents: 1);
        await using var _ = stand;

        var m1 = await stand.BindAsync(1, AggregationKind.Sum, Shifted);
        var m3 = await stand.BindAsync(3, AggregationKind.Sum, Shifted);
        var m4 = await stand.BindAsync(4, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(new DateTime(2025, 11, 30, 19, 0, 0, DateTimeKind.Utc), 24 * 400, t => t < Local2026 ? 1m : 2m);

        var counter = new DbCommandCounter();
        var patcher = RecordingPatcher();
        await RunAsync(stand, patcher, Substitute.For<ICoverageJournal>(), counter, stand.Chain.PeriodKey.Value, Local2026, Local2026.AddYears(1));

        var written = Written(patcher);
        var cells = Assert.Single(written).Value;
        Assert.All(cells, c => Assert.True(c.Governed));
        Assert.Equal(1344m, cells.Single(c => c.ColumnDefId == stand.Month(1)).Value);
        Assert.Equal(1344m, cells.Single(c => c.ColumnDefId == stand.Month(3)).Value);
        Assert.Equal(1440m, cells.Single(c => c.ColumnDefId == stand.Month(4)).Value);

        var values = await stand.SourceValuesAsync(stand.Chain.TableInstanceId);
        Assert.Equal(1344m, values[m1.Id].Value);
        Assert.Equal(744, values[m1.Id].PointCount);
        Assert.Equal(672, values[m3.Id].PointCount);
        Assert.Equal(1440m, values[m4.Id].Value);

        // ⛔ Одне читання тега на всі прив'язки й місяці (Sum — без межових точок).
        var seen = counter.Tally.Snapshot();
        Assert.True(seen["SELECT ext.RawDataPoint"] == 1, seen.Format());
    }

    /// <remarks>
    /// Справжній патчер і обробник запису (контейнер, як у проді). ⛔ МУТАЦІЇ: (а) прибрати <c>Governed</c> у
    /// <c>WriteBindingCellsAsync</c> → після зняття позначки комірка лишається 5 (остання зміна в журналі — людська);
    /// (б) пропускати <c>UpsertSourceValuesAsync</c> для позначених комірок → значення PI лишається 744;
    /// (в) прибрати попередню перевірку <c>Unchanged</c> → повторний прогін теж не пише (обробник U-22), але кличе
    /// патчер — ловить тест кількості звернень, не цей.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Ручне_значення_не_перезаписується_PI_оновлюється_зняття_позначки_повертає_PI_повтор_нічого_не_пише()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var _ = stand;
        var binding = await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);

        // The mark alone decides once the binding has settled; for the first minutes see TypedBeforeBinding.
        await stand.Db.CellSourceBindings.Where(b => b.Id == binding.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.CreatedAt, DateTime.UtcNow.AddHours(-1)));
        stand.Db.ChangeTracker.Clear();

        // ⚠ svc-integration пише без грантів (контекст задачі інтеграції, P0); людина — сирим записом (див. SetManualAsync).
        await using var provider = BuildProvider();

        // (1) Перший прогін — значення PI в комірці.
        await RunInScopeAsync(provider, stand);
        Assert.Equal(744m, await stand.CellAsync(stand.Month(1)));
        Assert.Equal("Integration", await stand.LastOriginAsync(stand.Month(1)));

        // (2) Людина замінює PI ручним значенням (позначка D-603 + запис у журналі як із сітки).
        await stand.SetManualAsync(binding.Id, 5m);
        await stand.PointsAsync(Local2026.AddMinutes(30), 10, _ => 1m);
        await RunInScopeAsync(provider, stand);

        Assert.Equal(5m, await stand.CellAsync(stand.Month(1)));
        Assert.Equal(754m, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].Value);
        Assert.Contains(await stand.CoverageAsync(), c => c.Status == CollectionCoverage.ConflictKeptManual);

        // (3) Позначку знято (людина очистила комірку) — наступний синк повертає PI, хоч журнал і людський.
        await stand.ClearManualAsync();
        await RunInScopeAsync(provider, stand);
        Assert.Equal(754m, await stand.CellAsync(stand.Month(1)));
        Assert.Equal("Integration", await stand.LastOriginAsync(stand.Month(1)));

        // (4) Повтор без нових точок: ані аудиту, ані зміни значення PI.
        var audit = await stand.AuditCountAsync();
        var foldedAt = (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].FoldedAt;
        await RunInScopeAsync(provider, stand);
        Assert.Equal(audit, await stand.AuditCountAsync());
        Assert.Equal(foldedAt, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].FoldedAt);
    }

    /// <remarks>
    /// ⛔ МУТАЦІЯ: писати й закриті періоди (прибрати <c>Writable</c>) → патчер отримує комірку; прибрати
    /// <c>PeriodClosedRecorded</c> з гілки мапінгів — не ловиться тут (мапінгів немає), ловить подвійний рядок у Land.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Закритий_період_не_пише_комірок_але_зберігає_значення_PI_і_одну_подію()
    {
        var stand = await MonthlyStandAsync(PeriodState.Closed);
        await using var _ = stand;
        var binding = await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);

        var patcher = RecordingPatcher();
        var coverage = Substitute.For<ICoverageJournal>();
        await RunAsync(stand, patcher, coverage, new DbCommandCounter(), stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31));

        Assert.Empty(Written(patcher));
        Assert.Equal(744m, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].Value);
        var closed = Assert.Single(Events(coverage), e => e.Status == CollectionCoverage.SkippedPeriodClosed);
        Assert.Equal(stand.Chain.PeriodKey, closed.PeriodKey);
        await coverage.DidNotReceiveWithAnyArgs().RecordAsync(default, default, default!, default!, default);
    }

    /// <remarks>
    /// M1 наступного року «26.12–26.01»: точки кінця грудня 2026 збирає задача періоду 2026, а лягають вони в 2027.
    /// ⛔ МУТАЦІЇ: (а) брати лише період задачі (прибрати сусідів) → екземпляр 2027 не отримує нічого; (б) закритий
    /// сусід пишеться → патчер отримує екземпляр 2027 у другій фазі.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Вікно_через_межу_року_матеріалізує_сусідній_період_закритий_сусід_лише_значення_PI()
    {
        var stand = await YearlyStandAsync(documents: 1);
        await using var _ = stand;
        var next = await stand.NextYearAsync(PeriodState.Open);
        var binding = await stand.BindAsync(1, AggregationKind.Sum, Shifted);

        // Точки з місцевого 01.12.2026 до 01.02.2027 по 1: вікно M1 2027 (26.12.2026–26.01.2027) = 31 доба = 744.
        var december = Local2026.AddYears(1).AddMonths(-1);
        await stand.PointsAsync(december, 62 * 24, _ => 1m);

        // Збір кінця грудня — інтервал задачі періоду 2026.
        var patcher = RecordingPatcher();
        var coverage = Substitute.For<ICoverageJournal>();
        await RunAsync(stand, patcher, coverage, new DbCommandCounter(), stand.Chain.PeriodKey.Value,
            new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var written = Written(patcher);
        Assert.Equal(744m, Assert.Single(written[next.TableInstanceId]).Value);
        Assert.False(written.ContainsKey(stand.Chain.TableInstanceId)); // M1 2026: точок немає — «немає даних», не пишемо.
        Assert.Equal(744m, (await stand.SourceValuesAsync(next.TableInstanceId))[binding.Id].Value);

        // Сусід закритий: значення PI оновлюється (відповідь 11), комірки — ні, подія — за період сусіда.
        await stand.SetStateAsync(next.PeriodKey.Value, PeriodState.Closed);
        await stand.PointsAsync(december.AddDays(40).AddMinutes(30), 10, _ => 1m);
        patcher.ClearReceivedCalls();
        coverage.ClearReceivedCalls();
        await RunAsync(stand, patcher, coverage, new DbCommandCounter(), stand.Chain.PeriodKey.Value,
            new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 20, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(Written(patcher).ContainsKey(next.TableInstanceId));
        Assert.Equal(754m, (await stand.SourceValuesAsync(next.TableInstanceId))[binding.Id].Value);
        Assert.Contains(Events(coverage), e => e.Status == CollectionCoverage.SkippedPeriodClosed && e.PeriodKey == next.PeriodKey);
    }

    /// <remarks>
    /// ⛔ МУТАЦІЯ: гілка прив'язок замість гілки мапінгів (або мапінг із <c>Governed</c>) → у записі мапінгу
    /// <c>Governed = true</c>; ігнорувати <c>CellBindings = false</c> → у другому прогоні два виклики патчера.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Мапінг_із_рядком_працює_як_доти_поруч_із_прив_язкою()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var _ = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var legacyField = await stand.LegacyMapAsync(stand.Chain.ColumnDefIds[1]);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await stand.PointsAsync(Local2026, 10, _ => 3m, legacyField);

        var patcher = RecordingPatcher();
        await RunAsync(stand, patcher, Substitute.For<ICoverageJournal>(), new DbCommandCounter(), stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31));

        var calls = Calls(patcher);
        Assert.Equal(2, calls.Count);
        var legacy = Assert.Single(calls.SelectMany(c => c), c => c.ColumnDefId == stand.Chain.ColumnDefIds[1]);
        Assert.Equal(30m, legacy.Value);
        Assert.False(legacy.Governed);
        Assert.True(Assert.Single(calls.SelectMany(c => c), c => c.ColumnDefId == stand.Month(1)).Governed);

        patcher.ClearReceivedCalls();
        await RunAsync(stand, patcher, Substitute.For<ICoverageJournal>(), new DbCommandCounter(), stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31), cellBindings: false);
        var only = Assert.Single(Calls(patcher));
        Assert.Equal(stand.Chain.ColumnDefIds[1], Assert.Single(only).ColumnDefId);
    }

    /// <summary>A document the cell bindings could not be written into does not stop the field mappings of the same job.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-silent-read-limits")]
    public async Task A_failed_binding_write_does_not_stop_the_field_mappings()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var _ = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var legacyField = await stand.LegacyMapAsync(stand.Chain.ColumnDefIds[1]);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await stand.PointsAsync(Local2026, 10, _ => 3m, legacyField);

        var patcher = Substitute.For<ICellPatcher>();
        patcher
            .ApplyIntegrationBatchAsync(Arg.Any<IReadOnlyList<IntegrationInstanceWrite>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<IntegrationBatchOutcome>>>(_ => throw new InvalidOperationException("bindings"));
        patcher
            .ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(call => new IntegrationWriteResult(((IReadOnlyList<IntegrationCellValue>)call[3]).Count, []));

        var error = await Assert.ThrowsAnyAsync<EcrException>(() => RunAsync(
            stand, patcher, Substitute.For<ICoverageJournal>(), new DbCommandCounter(), stand.Chain.PeriodKey.Value,
            Local2026, Local2026.AddDays(31)));

        Assert.Equal("1", error.Details!["count"]);
        await patcher.Received(1).ApplyIntegrationAsync(
            stand.Chain.DocumentId, stand.Chain.TableInstanceId, Arg.Any<PeriodKey>(),
            Arg.Is<IReadOnlyList<IntegrationCellValue>>(c => c.Any(x => x.ColumnDefId == stand.Chain.ColumnDefIds[1])),
            Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// 12 прив'язок (M1..M12, половина за часом зі зсунутим вікном) на одному тезі, 2 і 6 документів: звернень до бази
    /// РІВНО стільки ж (патчер — підробка, тож лічиться читання, згортка й MERGE). Задача прив'язок — одна на таблицю.
    /// ⛔ МУТАЦІЇ: (а) згортка всередині циклу екземплярів → звернень більше на 6 документах; (б) стан комірок чи MERGE
    /// на екземпляр → те саме; (в) <c>AddBindingTargetsAsync</c> без групування → адресатів прив'язок 6, а не 1.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    [Trait("Performance", "D-603 sync")]
    public async Task Кількість_звернень_до_бази_не_залежить_від_кількості_документів()
    {
        var small = await MeasureAsync(documents: 2);
        var large = await MeasureAsync(documents: 6);

        Assert.True(small.Seen.Total == large.Seen.Total, $"2 документи:\n{small.Seen.Format()}\n6 документів:\n{large.Seen.Format()}");
        Assert.True(large.Seen["SELECT ext.RawDataPoint"] <= 3, large.Seen.Format()); // точки + дві межові на тег
        Assert.Equal(1, large.Seen["MERGE ext.CellSourceValue"]);
        Assert.Equal(6, large.PatcherCalls);
        Assert.Equal(6 * 12, large.SourceValues);
        Assert.Equal(1, large.BindingTargets);
    }

    /// <summary>
    /// ✎ Огляд #1352 (MED): збій розбору пізнішого екземпляра пакета — первинний виняток задачі; збій постановки
    /// перерахунку вже записаних після нього (тут — скасування) його не підміняє, а постановка однаково викликається.
    /// </summary>
    /// <remarks>⛔ ДОКАЗ: повернути постановку в <c>finally</c> з <c>ct</c> — задача кидає OCE замість первинного, червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Збій_постановки_після_збою_пакета_не_підміняє_первинний_виняток()
    {
        var stand = await YearlyStandAsync(documents: 2);
        await using var _ = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), 24 * 40, _ => 1m);

        // Перший екземпляр записано; другий — вердикт про дані, а розбір по комірці падає збоєм (не вердиктом).
        var patcher = Substitute.For<ICellPatcher>();
        patcher
            .ApplyIntegrationBatchAsync(Arg.Any<IReadOnlyList<IntegrationInstanceWrite>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<IntegrationBatchOutcome>>(
                [.. ((IReadOnlyList<IntegrationInstanceWrite>)call[0]).Select((w, i) => i == 0
                    ? new IntegrationBatchOutcome(new IntegrationWriteResult(w.Cells.Count, []), null)
                    : new IntegrationBatchOutcome(null, new BusinessRuleException("ECR-CELL-0422", "batch refused")))]));
        patcher
            .ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IntegrationWriteResult>>(_ => throw new InvalidOperationException("розбір упав"));
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger
            .RequestManyAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Is(CascadeOrigins.System), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<CalculationTarget, string>>>(_ => throw new OperationCanceledException());

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var job = new MaterializeCollectedDataJob(
            db, patcher, Substitute.For<ICoverageJournal>(), new IntegrationActor(db, new JobActorScope()),
            recalculation: trigger, clock: new TestClock(AfterAll));

        var error = await Assert.ThrowsAnyAsync<EcrException>(() => job.ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                stand.Chain.PeriodKey.Value, Local2026, Local2026.AddYears(1), true),
            Substitute.For<IJobProgress>(),
            CancellationToken.None));
        Assert.Equal("1", error.Details!["count"]);

        // Записаний перший екземпляр однаково поставлено на перерахунок — одним викликом, без скасування.
        await trigger.Received(1).RequestManyAsync(
            Arg.Is<IReadOnlyCollection<CalculationTarget>>(t => t.Count == 1), Arg.Any<IReadOnlyCollection<int>>(), Arg.Is(CascadeOrigins.System), CancellationToken.None);
    }

    private async Task<(CommandTallySnapshot Seen, int PatcherCalls, int SourceValues, int BindingTargets)> MeasureAsync(int documents)
    {
        var stand = await YearlyStandAsync(documents);
        await using var _ = stand;
        for (var m = 1; m <= 12; m++)
        {
            await stand.BindAsync(
                m,
                m % 2 == 0 ? AggregationKind.TimeWeightedAvg : AggregationKind.Sum,
                m % 2 == 0 ? Shifted : CellWindowSpec.CalendarMonth);
        }

        await stand.PointsAsync(new DateTime(2025, 11, 30, 19, 0, 0, DateTimeKind.Utc), 24 * 400, _ => 1m);

        var counter = new DbCommandCounter();
        var patcher = RecordingPatcher();
        await RunAsync(stand, patcher, Substitute.For<ICoverageJournal>(), counter, stand.Chain.PeriodKey.Value, Local2026, Local2026.AddYears(1));
        var seen = counter.Tally.Snapshot();

        var sourceValues = 0;
        foreach (var instance in stand.Instances)
        {
            sourceValues += (await stand.SourceValuesAsync(instance)).Count;
        }

        var targets = await MaterializationTargets.FindAsync(
            stand.Db, stand.EntityId, stand.Chain.ProjectId, null, null, null, CancellationToken.None);

        // Заведення екземплярів із гілкою прив'язок перекладається в SQL (нічого не бракує — нічого й не заводить).
        await MaterializationTargets.EnsureInstancesAsync(
            stand.Db, new RowStore(stand.Db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(AfterAll)),
            stand.EntityId, stand.Chain.ProjectId, null, null, null, CancellationToken.None);

        var bound = targets.Where(t => t.HasBindings).ToList();
        if (bound.Count == 1)
        {
            Assert.Equal(stand.Instances.Min(), bound[0].TableInstanceId);
        }

        return (seen, Calls(patcher).Count, sourceValues, bound.Count);
    }

    // ---------------------------------------------------------------- прогін

    private async Task RunAsync(
        Stand stand, ICellPatcher patcher, ICoverageJournal coverage, DbCommandCounter counter,
        int periodKey, DateTime fromUtc, DateTime toUtc, bool cellBindings = true)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(counter)
            .Options);

        var job = new MaterializeCollectedDataJob(
            db, patcher, coverage, new IntegrationActor(db, new JobActorScope()),
            recalculation: null, clock: new TestClock(AfterAll));

        counter.Tally.Reset();
        await job.ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                periodKey, fromUtc, toUtc, cellBindings),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    private static async Task RunInScopeAsync(ServiceProvider provider, Stand stand)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    /// <summary>Контейнер як у проді (див. <c>MaterializeIntegrationActorTests</c>): застосунок + інфраструктура + автор задачі.</summary>
    private ServiceProvider BuildProvider(Action<IServiceCollection>? change = null)
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(sql.ConnectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);
        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(new NoHttpRequestUser(), sp.GetRequiredService<JobActorScope>()));

        // ⚠ Черга перерахунку — підробка (Quartz у глобальному репозиторії, див. MaterializeIntegrationActorTests).
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        change?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static ICellPatcher RecordingPatcher()
    {
        var patcher = Substitute.For<ICellPatcher>();
        patcher
            .ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(call => new IntegrationWriteResult(((IReadOnlyList<IntegrationCellValue>)call[3]).Count, []));

        // ✎ D-603: пакетний режим підробки — поштучні виклики (як тіло порту за замовчуванням), щоб `Calls` бачив кожен екземпляр.
        patcher
            .ApplyIntegrationBatchAsync(Arg.Any<IReadOnlyList<IntegrationInstanceWrite>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var outcomes = new List<IntegrationBatchOutcome>();
                foreach (var write in (IReadOnlyList<IntegrationInstanceWrite>)call[0])
                {
                    outcomes.Add(new IntegrationBatchOutcome(
                        await patcher.ApplyIntegrationAsync(write.DocumentId, write.TableInstanceId, write.PeriodKey, write.Cells, default),
                        null));
                }

                return (IReadOnlyList<IntegrationBatchOutcome>)outcomes;
            });
        return patcher;
    }

    private static List<IReadOnlyList<IntegrationCellValue>> Calls(ICellPatcher patcher)
        => [.. patcher.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellPatcher.ApplyIntegrationAsync))
            .Select(c => (IReadOnlyList<IntegrationCellValue>)c.GetArguments()[3]!)];

    private static Dictionary<long, IReadOnlyList<IntegrationCellValue>> Written(ICellPatcher patcher)
        => patcher.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellPatcher.ApplyIntegrationAsync))
            .GroupBy(c => (long)c.GetArguments()[1]!)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<IntegrationCellValue>)[.. g.SelectMany(c => (IReadOnlyList<IntegrationCellValue>)c.GetArguments()[3]!)]);

    private static List<CoverageEvent> Events(ICoverageJournal coverage)
        => [.. coverage.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICoverageJournal.RecordManyAsync))
            .SelectMany(c => (IReadOnlyList<CoverageEvent>)c.GetArguments()[0]!)];

    // ---------------------------------------------------------------- стенд

    /// <summary>Річний проєкт 2026 з колонками M1..M12, один рядок; <paramref name="documents"/> документів.</summary>
    private async Task<Stand> YearlyStandAsync(int documents)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1, monthColumns: 12);
        var db = builder.CreateContext();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Period SET PeriodEnd = {new DateOnly(2026, 12, 31)} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {chain.PeriodKey.Value}");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Yearly} WHERE Id = {chain.ProjectId}");

        var stand = await StandAsync(builder, chain, db, PeriodState.Open);
        for (var i = 1; i < documents; i++)
        {
            await stand.AddDocumentAsync();
        }

        return stand;
    }

    /// <summary>Місячний проєкт (січень 2026) з колонками M1..M12, один рядок, один документ.</summary>
    private async Task<Stand> MonthlyStandAsync(PeriodState state)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1, monthColumns: 12);
        return await StandAsync(builder, chain, builder.CreateContext(), state);
    }

    private async Task<Stand> StandAsync(TestDocumentBuilder builder, TestDocument chain, EcrDbContext db, PeriodState state)
    {
        var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, AfterAll);
        if (state != PeriodState.Open)
        {
            period.TransitionTo(state, AfterAll);
        }

        await db.SaveChangesAsync();

        // Якір — «сирий» мапінг тега (TargetRowKey NULL, D-118): ним прив'язки й збирають.
        var mapId = await CellSourceBindingTestKit.RawFieldMapAsync(db, chain.MonthColumnDefIds[0]);
        var map = await db.EntityFieldMaps.AsNoTracking().SingleAsync(m => m.Id == mapId);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, chain, 0);

        return new Stand(sql.ConnectionString, builder, db, chain, map.SourceEntityId, mapId, map.SourceField, rowKey);
    }

    private sealed class Stand(
        string connectionString, TestDocumentBuilder builder, EcrDbContext db, TestDocument chain,
        int entityId, int mapId, string field, string rowKey) : IAsyncDisposable
    {
        public EcrDbContext Db => db;

        public TestDocument Chain => chain;

        public int EntityId => entityId;

        public List<long> Instances { get; } = [chain.TableInstanceId];

        public int Month(int month) => chain.MonthColumnDefIds[month - 1];

        public string Field => @field;

        public Task<CellSourceBinding> BindAsync(int month, AggregationKind kind, CellWindowSpec window)
            => BindColumnAsync(Month(month), kind, window);

        public async Task<CellSourceBinding> BindColumnAsync(int columnDefId, AggregationKind kind, CellWindowSpec window)
        {
            var binding = CellSourceBinding.Create(
                mapId, chain.TableDefId, columnDefId, rowKey, kind, isStep: false, window, allowManualOverride: true,
                await CellSourceBindingTestKit.AnyUserIdAsync(db), AfterAll);
            db.CellSourceBindings.Add(binding);
            await db.SaveChangesAsync();
            return binding;
        }

        /// <summary>Мапінг тієї самої сутності з адресатом-рядком (шлях до D-603).</summary>
        public async Task<string> LegacyMapAsync(int columnDefId)
        {
            var legacyField = $"Legacy_{Guid.NewGuid():N}"[..20];
            var map = EntityFieldMap.ToColumn(entityId, legacyField, columnDefId);
            map.SetMaterialization(rowKey, AggregationKind.Sum);
            db.EntityFieldMaps.Add(map);
            await db.SaveChangesAsync();
            return legacyField;
        }

        public async Task PointsAsync(DateTime firstUtc, int hours, Func<DateTime, decimal> value, string? onField = null)
        {
            var points = Enumerable.Range(0, hours)
                .Select(h => firstUtc.AddHours(h))
                .Select(t => new SourceDataPoint(onField ?? field, t, value(t), null, null, "Good"))
                .ToList();
            var store = new CollectionStore(db, new TestClock(AfterAll));
            var run = await store.StartRunAsync(entityId, firstUtc, firstUtc.AddHours(hours), false, null, CancellationToken.None);
            await store.UpsertRawPointsAsync(run, entityId, points, CancellationToken.None);
        }

        /// <summary>Ще один документ проєкту з екземпляром тієї самої таблиці й тим самим рядком.</summary>
        public async Task AddDocumentAsync(int months = 1)
        {
            var document = new Document(chain.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, AfterAll);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            Instances.Add(await InstanceAsync(document.Id, chain.PeriodKey));
            for (var month = 2; month <= months; month++)
            {
                await InstanceAsync(document.Id, new PeriodKey(202600 + month));
            }
        }

        /// <summary>Період 2027 (рік) з екземпляром таблиці того самого документа.</summary>
        public async Task<TestPeriodInstance> NextYearAsync(PeriodState state)
        {
            var next = await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202701));
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Period SET PeriodEnd = {new DateOnly(2027, 12, 31)} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = 202701");
            await SetStateAsync(202701, state);
            return next;
        }

        public async Task SetStateAsync(int periodKey, PeriodState state)
        {
            db.ChangeTracker.Clear();
            var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == periodKey);
            if (period.State == PeriodState.Scheduled)
            {
                period.TransitionTo(PeriodState.Open, AfterAll);
            }

            if (state != period.State)
            {
                period.TransitionTo(state, AfterAll);
            }

            await db.SaveChangesAsync();
        }

        public async Task<Dictionary<int, CellSourceValue>> SourceValuesAsync(long instanceId)
            => await db.CellSourceValues.AsNoTracking()
                .Where(v => v.TableInstanceId == instanceId)
                .ToDictionaryAsync(v => v.BindingId);

        /// <summary>Ручне значення замість PI: значення в комірці, рядок журналу «з сітки», позначка D-603.</summary>
        public async Task SetManualAsync(int bindingId, decimal value)
        {
            var columnId = Month(1);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE doc.CellValue SET ValueNumeric = {value}
                 WHERE PeriodKey = {chain.PeriodKey.Value} AND TableRowId = {chain.RowIds[0]} AND ColumnDefId = {columnId};
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                     OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                VALUES (SYSUTCDATETIME(), {chain.PeriodKey.Value}, {chain.DocumentId}, {chain.RowIds[0]}, {rowKey},
                        {columnId}, N'744', N'5', 1, N'UserEdit', 0);
                """);

            db.CellFormulaOverrides.Add(CellFormulaOverride.ReplacingPi(
                new CellAddress(chain.PeriodKey, chain.RowIds[0], columnId), chain.TableInstanceId, bindingId,
                "manual instead of PI (test)", await CellSourceBindingTestKit.AnyUserIdAsync(db), AfterAll));
            await db.SaveChangesAsync();
        }

        public Task<int> ClearManualAsync()
            => db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM doc.CellFormulaOverride WHERE PeriodKey = {chain.PeriodKey.Value} AND TableRowId = {chain.RowIds[0]}");

        public async Task<decimal?> CellAsync(int columnDefId)
            => await ScalarAsync(
                $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {chain.PeriodKey.Value} "
                + $"AND TableRowId = {chain.RowIds[0]} AND ColumnDefId = {columnDefId}") is decimal d ? d : null;

        public async Task<string?> LastOriginAsync(int columnDefId)
            => (string?)await ScalarAsync(
                $"SELECT TOP 1 Origin FROM aud.CellChange WHERE DocumentId = {chain.DocumentId} "
                + $"AND TableRowId = {chain.RowIds[0]} AND ColumnDefId = {columnDefId} ORDER BY ChangedAt DESC, Id DESC");

        public async Task<int> AuditCountAsync()
            => Convert.ToInt32(
                await ScalarAsync($"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {chain.DocumentId}"),
                System.Globalization.CultureInfo.InvariantCulture);

        public async Task<List<(string Status, int? PeriodKey)>> CoverageAsync()
        {
            var rows = await db.CollectionCoverages.AsNoTracking()
                .Where(c => c.SourceEntityId == entityId && c.Status != null)
                .Select(c => new { c.Status, c.PeriodKey })
                .ToListAsync();
            return [.. rows.Select(r => (r.Status!, r.PeriodKey))];
        }

        public async ValueTask DisposeAsync()
        {
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync();
            await db.DisposeAsync();
        }

        public async Task<long> InstanceAsync(long documentId, PeriodKey periodKey)
        {
            var loader = new BulkCellLoader(connectionString, 1000);
            var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(periodKey, instanceId, documentId, chain.TableDefId, AfterAll));
            db.TableRows.Add(new TableRow(periodKey, rowId, instanceId, RowKey.Create(rowKey), 1, AfterAll));
            await db.SaveChangesAsync();
            return instanceId;
        }

        private async Task<object?> ScalarAsync(string query)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            var result = await command.ExecuteScalarAsync();
            return result is DBNull ? null : result;
        }
    }

    /// <summary><c>Ecr.Api.Auth.CurrentUser</c> поза HTTP-запитом.</summary>
    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
