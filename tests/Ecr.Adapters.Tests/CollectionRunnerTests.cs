using System.Diagnostics;
using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests;

/// <summary>
/// Поведінка збору при відмові джерела і при зміні одиниці (ФВ-11.3, ФВ-16.9).
/// </summary>
/// <remarks>
/// ⚠ Тут перевіряється саме те, що ззовні не видно: простій джерела має бути
/// <b>затримкою, а не втратою</b>, і дізнатися про це можна лише за журналом
/// покриття. Система, яка «нічого не повідомляє», і система, яка «нічого не
/// зібрала», для користувача виглядають однаково.
/// </remarks>
public sealed class CollectionRunnerTests
{
    private const int SourceEntityId = 42;
    private const int KilogramId = 1;
    private const int TonneId = 2;
    private const int StdCubicMetrePerHourId = 3;
    private const int StdCubicMetrePerDayId = 4;

    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відмова_джерела_не_кидає_винятку_і_лишає_діапазон_непокритим()
    {
        var world = new World();
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<CollectionResult>>(_ => throw new HttpRequestException("AF недоступний"));

        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        // ⚠ Покриття НЕ пишеться: саме порожнеча в журналі відправляє діапазон
        // у наздоганяння. Записане наперед покриття було б дірою, якої більше
        // ніхто не знайде.
        await world.Store.DidNotReceive().WriteCoverageAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Count > 0), Arg.Any<CancellationToken>());

        // Прогін завершується зі станом «Degraded» — це затримка, не збій.
        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Degraded", Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Успішний_збір_пише_покриття_і_завершує_прогін_успіхом()
    {
        var world = new World();
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CollectionResult(
                [new SourceDataPoint("tag", Now.AddHours(-2), 10m, null, "kg", "Good")], [], null));

        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        await world.Store.Received().WriteCoverageAsync(
            Arg.Any<long>(), SourceEntityId,
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Count > 0), Arg.Any<CancellationToken>());

        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Succeeded", Arg.Any<int>(), null, Arg.Any<CancellationToken>());
    }

    [Fact(Timeout = 15000)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "I1-04")]
    public async Task Прогалина_що_не_дочитується_не_голодує_запитаний_діапазон()
    {
        // Покриття порожнє: прогалина 45 діб, на якій джерело «висне» до спрацювання годинника
        // прогону (послідовний PiSqlClient на великій прогалині). ⛔ МУТАЦІЙНИЙ ДОКАЗ: повернути в
        // PlanAsync порядок «давнє першим» — свіжий діапазон не читається, точки немає, покриття немає.
        var from = Now.AddDays(-1);
        var world = new World(maxRunDuration: TimeSpan.FromSeconds(2));
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<CollectionRequest>(0).FromUtc < from
                ? NeverAsync(call.ArgAt<CancellationToken>(1))
                : Task.FromResult(new CollectionResult(
                    [new SourceDataPoint("tag", Now.AddHours(-2), 10m, null, "kg", "Good")], [], null)));

        await world.Runner.RunAsync(SourceEntityId, from, Now, world.Progress, CancellationToken.None);

        await world.Store.Received().UpsertRawPointsAsync(
            Arg.Any<long>(), SourceEntityId,
            Arg.Is<IReadOnlyList<SourceDataPoint>>(p => p.Count == 1 && p[0].Timestamp == Now.AddHours(-2)),
            Arg.Any<CancellationToken>());
        await world.Store.Received().WriteCoverageAsync(
            Arg.Any<long>(), SourceEntityId,
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Contains(new TimeInterval(from, Now))),
            Arg.Any<CancellationToken>());

        // Прогін фіксує початок усього прочитаного, а не лише запитаного діапазону.
        await world.Store.Received().StartRunAsync(
            SourceEntityId, from - CollectionRunner.CatchUpLookback, Now, true, Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "I1-01")]
    public async Task RunAsync_повертає_мітку_найранішої_точки_яку_дописало_наздоганяння()
    {
        // Покриття порожнє: прогалина [from − 45 діб, from) читається разом із запитаним діапазоном.
        var from = Now.AddDays(-1);
        var late = from.AddDays(-10);
        var world = new World();
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<CollectionRequest>(0).FromUtc < from
                ? new CollectionResult([new SourceDataPoint("tag", late, 3m, null, "kg", "Good")], [], null)
                : new CollectionResult([new SourceDataPoint("tag", Now.AddHours(-2), 10m, null, "kg", "Good")], [], null));

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: повертати `fromUtc` замість мітки найранішої записаної точки —
        // задача матеріалізації не дізнається, що змінився минулий місяць.
        var summary = await world.Runner.RunAsync(SourceEntityId, from, Now, world.Progress, CancellationToken.None);

        Assert.Equal((late, 2), (summary.ReadFromUtc, summary.PointsWritten));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "I1-01")]
    public async Task RunAsync_без_давніших_точок_повертає_запитаний_початок()
    {
        // Прогалина, за яку джерело нічого не дало, не розширює матеріалізацію: інакше закритий
        // місяць щопрогону отримував би задачу (і SkippedPeriodClosed) без жодної нової точки.
        var from = Now.AddDays(-1);
        var world = new World();
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<CollectionRequest>(0).FromUtc < from
                ? new CollectionResult([], [], null)
                : new CollectionResult([new SourceDataPoint("tag", Now.AddHours(-2), 10m, null, "kg", "Good")], [], null));

        var summary = await world.Runner.RunAsync(SourceEntityId, from, Now, world.Progress, CancellationToken.None);

        Assert.Equal(from, summary.ReadFromUtc);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-16.9")]
    [Trait("Requirement", "ФВ-12.9")]
    public async Task Зміна_UOM_атрибута_ставить_на_паузу_лише_його_мапінг_а_решта_збирається()
    {
        var world = new World();
        world.Maps.Add(Map(sourceUnitId: KilogramId));
        var other = EntityFieldMap.ToColumn(SourceEntityId, "other", columnDefId: 8);
        other.SetUnits(KilogramId, TonneId);
        world.Maps.Add(other);

        // «tag» повертає тонни там, де оголошено кілограми; «other» — як оголошено.
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<CollectionRequest>(0).SourcePath == "tag"
                ? new CollectionResult([new SourceDataPoint("tag", Now.AddHours(-2), 10m, null, "t", "Good")], [], null)
                : new CollectionResult([new SourceDataPoint("other", Now.AddHours(-2), 5m, null, "kg", "Good")], [], null));

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: повернути в SaveAsync кидок `EnsureDeclaredUnit`
        // — прогін знову падає цілим, і тут червоніє відсутність винятку.
        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        await world.Store.Received(1).PauseForSourceUnitChangeAsync(
            Arg.Any<int>(), "t", TonneId, Arg.Any<CancellationToken>());

        // Точки «other» записані, точки «tag» — ні: мовчазної конверсії немає.
        await world.Store.Received().UpsertRawPointsAsync(
            Arg.Any<long>(), SourceEntityId,
            Arg.Is<IReadOnlyList<SourceDataPoint>>(p => p.Count == 1 && p[0].SourcePath == "other"),
            Arg.Any<CancellationToken>());
        await world.Store.DidNotReceive().UpsertRawPointsAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<SourceDataPoint>>(p => p.Any(x => x.SourcePath == "tag")),
            Arg.Any<CancellationToken>());

        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Degraded", Arg.Is<int>(n => n > 0),
            Arg.Is<string?>(m => CollectionRunnerMessageEnvelopeTests.IsReason(
                m, "jobs.collectionUnitChanged", "ECR-INT-0422")),
            Arg.Any<CancellationToken>());

        // Інтервал непокритий: після рішення людини його забере наздоганяння.
        await world.Store.DidNotReceive().WriteCoverageAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Count > 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-16.9")]
    [Trait("Finding", "Z2-02")]
    public async Task Абревіатура_PI_Sm3_слеш_h_відповідає_Sm3_per_h_і_не_ставить_паузу()
    {
        // PI віддає `UnitsAbbreviation` = «Sm3/h»; код довідника — `Sm3_per_h` (`EcrCode` без `/`).
        var world = new World();
        var map = EntityFieldMap.ToColumn(SourceEntityId, "tag", columnDefId: 7);
        map.SetUnits(StdCubicMetrePerHourId, null);
        world.Maps.Add(map);
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CollectionResult([new SourceDataPoint("tag", Now.AddHours(-2), 3.6m, null, "Sm3/h", "Good")], [], null));

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: повернути в `IsDeclaredUnit` пряме `Units.TryGetValue(symbol)` → «Sm3/h» не
        // знайдено, мапінг на паузі, точку не записано — червоний.
        await world.Runner.RunAsync(SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        await world.Store.DidNotReceive().PauseForSourceUnitChangeAsync(
            Arg.Any<int>(), Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
        await world.Store.Received().UpsertRawPointsAsync(
            Arg.Any<long>(), SourceEntityId,
            Arg.Is<IReadOnlyList<SourceDataPoint>>(p => p.Count == 1 && p[0].SourcePath == "tag"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-16.9")]
    [Trait("Finding", "Z2-02")]
    public async Task Абревіатура_PI_Sm3_слеш_d_при_оголошеній_Sm3_per_h_ставить_паузу_з_одиницею_довідника()
    {
        // ФВ-16.9 зберігається: справжня зміна UOM (h → d) — пауза, і пауза знає одиницю довідника
        // (`Sm3_per_day`), тож людина може прийняти її без вибору вручну.
        var world = new World();
        var map = EntityFieldMap.ToColumn(SourceEntityId, "tag", columnDefId: 7);
        map.SetUnits(StdCubicMetrePerHourId, null);
        world.Maps.Add(map);
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CollectionResult([new SourceDataPoint("tag", Now.AddHours(-2), 86.4m, null, "Sm3/d", "Good")], [], null));

        await world.Runner.RunAsync(SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: `actualId` за прямим пошуком коду → null замість Sm3_per_day — червоний.
        await world.Store.Received(1).PauseForSourceUnitChangeAsync(
            Arg.Any<int>(), "Sm3/d", StdCubicMetrePerDayId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-11.7")]
    public async Task Збирач_передає_в_сховище_точку_в_одиниці_джерела_а_не_в_цільовій()
    {
        // Мапінг оголошує: у джерелі кілограми, у документі — тонни. Джерело
        // повертає саме кілограми, тобто розбіжності немає і пауза не потрібна.
        var world = new World();
        world.Maps.Add(Map(sourceUnitId: KilogramId));
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CollectionResult(
                [new SourceDataPoint("tag", Now.AddHours(-2), 2500m, null, "kg", "Good")], [], null));

        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        // ⛔ У сирий шар іде рівно те, що дало джерело: 2500 кг, а не 2.5 т.
        // Конверсія — справа матеріалізації (ФВ-16.10), не збору.
        // МУТАЦІЙНИЙ ДОКАЗ: у `CollectionRunner.SaveAsync` перевести прийняті
        // точки в цільову одиницю мапінгу перед `UpsertRawPointsAsync` →
        // червоніє саме це твердження.
        // ⚠ Викликів може бути кілька (наздоганяння + запитаний діапазон
        // читаються окремо), тому перевіряється, що КОЖЕН запис — в одиниці
        // джерела, а не лише що один такий був.
        await world.Store.Received().UpsertRawPointsAsync(
            Arg.Any<long>(), SourceEntityId,
            Arg.Is<IReadOnlyList<SourceDataPoint>>(p =>
                p.Count == 1 && p[0].ValueNumeric == 2500m && p[0].SourceUnitSymbol == "kg"),
            Arg.Any<CancellationToken>());
        await world.Store.DidNotReceive().UpsertRawPointsAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<SourceDataPoint>>(p =>
                p.Any(x => x.ValueNumeric != 2500m || x.SourceUnitSymbol != "kg")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-11.2")]
    [Trait("Requirement", "ФВ-13.17")]
    public async Task Незареєстрований_транспорт_відмовляє_зрозуміло()
    {
        var world = new World(transport: ExternalTransport.PiWebApi);
        world.Source.Transport.Returns(ExternalTransport.PiSqlClient);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => world.Runner.RunAsync(
                SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None));

        Assert.Equal("ECR-INT-0503", error.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Вимкнена_сутність_джерела_відмовляє_а_не_мовчить()
    {
        var world = new World();
        world.Store.FindSourceEntityAsync(SourceEntityId, Arg.Any<CancellationToken>())
            .Returns((SourceEntity?)null);

        // ⚠ Саме виняток, а не тихий вихід: розклад, який посилається на
        // неіснуючу сутність, не полагодиться сам, і мовчазний пропуск
        // виглядав би як успішний збір без даних.
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => world.Runner.RunAsync(
                SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None));

        Assert.Equal("ECR-INT-0503", error.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "H-20")]
    public async Task Відмова_в_автентифікації_валить_прогін_і_не_йде_в_наздоганяння()
    {
        // ⛔ Регресія, яку ловить цей тест: `401` знову гаситься у звичайну
        // відмову джерела. Тоді прогін стане «Degraded», винятку не буде,
        // задача завершиться успішно — і система з неправильними обліковими
        // даними виглядатиме як справна, що мовчить (`H-20`).
        var world = new World();
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<CollectionResult>>(_ => throw new SourceAuthenticationException(
                "ECR-INT-0503", "PI Web API відповів 401."));

        var error = await Assert.ThrowsAsync<SourceAuthenticationException>(
            () => world.Runner.RunAsync(
                SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None));

        // 1. Прогін — саме «Failed», і в тексті назване ДЖЕРЕЛО: у зведенні з
        //    двадцяти сутностей рядок «збір не вдався» не каже, куди йти.
        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(),
            "Failed",
            Arg.Any<int>(),
            Arg.Is<string?>(m => m != null
                                 && m.Contains("STACK-1", StringComparison.Ordinal)
                                 && CollectionFailure.IsAuthenticationRefusal(m)
                                 && CollectionRunnerMessageEnvelopeTests.IsReason(
                                     m, CollectionFailure.AuthenticationRefusedKey, null)),
            Arg.Any<CancellationToken>());

        Assert.Contains("STACK-1", error.Message, StringComparison.Ordinal);

        // 2. Черга повторів порожня: жодного другого запиту з тими самими
        //    обліковими даними — ні по інших атрибутах, ні по інших інтервалах.
        await world.Source.Received(1).ReadAsync(
            Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>());

        // 3. Покриття не пишеться: даних немає, і позначати інтервал зібраним
        //    означало б сховати дірку назавжди.
        await world.Store.DidNotReceive().WriteCoverageAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Count > 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "H-20")]
    public async Task Прострочений_квиток_дає_рівно_одну_спробу_перездобуття()
    {
        // ⛔ Регресія: або спроб стає більше однієї (джерело, що відмовляє
        // стало, отримує шквал запитів), або жодної — і довгий прогін падає
        // через квиток, який достатньо було перевипустити.
        var world = new World();
        world.Maps.Add(EntityFieldMap.ToColumn(SourceEntityId, "tagA", columnDefId: 7));
        world.Maps.Add(EntityFieldMap.ToColumn(SourceEntityId, "tagB", columnDefId: 8));

        var call = 0;
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<CollectionResult>>(_ =>
            {
                call++;

                // Перший атрибут читається успішно — джерело нас пустило.
                // Далі квиток «протухає» і не оживає навіть після переспроби.
                return call == 1
                    ? Task.FromResult(new CollectionResult(
                        [new SourceDataPoint("tagA", Now.AddHours(-2), 10m, null, null, "Good")], [], null))
                    : throw new SourceAuthenticationException("ECR-INT-0503", "401 після успішних відповідей.");
            });

        await Assert.ThrowsAsync<SourceAuthenticationException>(
            () => world.Runner.RunAsync(
                SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None));

        // Успіх + відмова + РІВНО одна переспроба. Четвертого звернення бути
        // не може: облікові дані не полагодяться від наполегливості.
        Assert.Equal(3, call);

        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Failed", Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "H-20")]
    public async Task Перша_ж_відмова_в_автентифікації_переспроби_не_отримує()
    {
        // ⚠ Різниця з попереднім тестом принципова: доки джерело нас жодного
        // разу не пустило, «прострочений квиток» пояснити нічим — це
        // неправильні облікові дані, і друга спроба лише подвоїть запис у
        // журналі невдалих входів на боці замовника.
        var world = new World();
        world.Maps.Add(EntityFieldMap.ToColumn(SourceEntityId, "tagA", columnDefId: 7));
        world.Maps.Add(EntityFieldMap.ToColumn(SourceEntityId, "tagB", columnDefId: 8));

        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<CollectionResult>>(_ => throw new SourceAuthenticationException(
                "ECR-INT-0503", "401 з першого ж запиту."));

        await Assert.ThrowsAsync<SourceAuthenticationException>(
            () => world.Runner.RunAsync(
                SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None));

        await world.Source.Received(1).ReadAsync(
            Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact(Timeout = 15000)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "Q-250")]
    public async Task Джерело_що_відповідає_але_надто_повільно_не_тримає_прогін_довше_ліміту()
    {
        // ⛔ Регресія, яку ловить цей тест: без загального watchdog-ліміту
        // прогін чекає на `IExternalDataSource.ReadAsync`, поки той не
        // завершиться сам, — а "напівживе" джерело (приймає з'єднання,
        // відповіді не віддає) не завершує його НІКОЛИ. `[Fact(Timeout =
        // 15000)]` перетворює це на `RED` за 15 с, а не на реальне
        // зависання прогону назавжди.
        var world = new World(maxRunDuration: TimeSpan.FromMilliseconds(200));

        // Джерело "відповідає", але не завершує запит, поки не скасують
        // токен, — так само, як реальний HttpClient чекав би на
        // "напівживий" PI Web API до спрацювання власного таймауту.
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<CollectionResult>>(callInfo => NeverAsync(callInfo.ArgAt<CancellationToken>(1)));

        var stopwatch = Stopwatch.StartNew();

        // ⚠ Прогін НЕ кидає виняток: джерело, що відповідає повільно, — це
        // затримка (ФВ-11.3), а не збій, і непрочитане йде в наздоганяння
        // мовчки, так само, як за звичайної відмови джерела.
        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        stopwatch.Stop();

        // Ліміт прогону — 200 мс; навіть із запасом на службові виклики це
        // на порядки менше за секунди-хвилини, які дало б відсутність
        // watchdog узагалі (тут — реальне "назавжди", бо `NeverAsync` не
        // завершується сам).
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"watchdog мав обірвати прогін значно швидше: минуло {stopwatch.Elapsed}.");

        // Прогін завершується як "Degraded" (затримка), не "Failed" (збій) —
        // той самий статус, що й за звичайної відмови джерела.
        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Degraded", Arg.Any<int>(),
            Arg.Is<string?>(m => CollectionRunnerMessageEnvelopeTests.IsReason(m, "jobs.collectionTimeout", "ECR-INT-0503")),
            Arg.Any<CancellationToken>());

        // Покриття НЕ пишеться за інтервал, що не встиг прочитатися: дірка
        // мусить лишитися видимою для наздоганяння.
        await world.Store.DidNotReceive().WriteCoverageAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Count > 0), Arg.Any<CancellationToken>());
    }

    [Fact(Timeout = 15000)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Defect", "source-test-hang")]
    public async Task Драйвер_що_ігнорує_токен_не_тримає_прогін_довше_ліміту()
    {
        // ⛔ source-test-hang (AC-1): драйвер ODBC PI SQL Client на напіввідкритому сокеті НЕ виконує скасування токена
        // — на відміну від `NeverAsync` вище. Було (CollectionRunner.cs, ReadAsync: `await adapter.ReadAsync(request,
        // ct)` без `WaitAsync`): watchdog скасовував токен, але прогін чекав драйвер — тут до `Fact(Timeout)` 15 с.
        var world = new World(maxRunDuration: TimeSpan.FromMilliseconds(200));
        var release = new TaskCompletionSource<CollectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => release.Task); // ⛔ токен навмисно ігнорується

        var stopwatch = Stopwatch.StartNew();

        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"ліміт прогону мав повернути керування, хоча драйвер висить: минуло {stopwatch.Elapsed}.");
        Assert.False(release.Task.IsCompleted);

        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Degraded", Arg.Any<int>(),
            Arg.Is<string?>(m => CollectionRunnerMessageEnvelopeTests.IsReason(m, "jobs.collectionTimeout", "ECR-INT-0503")),
            Arg.Any<CancellationToken>());

        release.SetCanceled();
    }

    /// <summary>Імітує "напівживе" джерело: відповідь ніколи не приходить сама.</summary>
    private static async Task<CollectionResult> NeverAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);

        // Недосяжно: `Task.Delay(Infinite, ct)` завершується лише винятком
        // скасування — ніколи звичайним поверненням.
        throw new InvalidOperationException("Unreachable.");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Тайм_аут_джерела_завершує_прогін_Degraded_а_не_лишає_Running()
    {
        // ⛔ Аудит 2026-09-16, §7.1. Тайм-аут `HttpClient` приходить як
        // `TaskCanceledException` — тобто `OperationCanceledException`, — і сирим
        // він минав УСІ три захисти: `ReadAsync`'s `catch
        // (OperationCanceledException) { throw; }`, watchdog-гілку в `RunAsync`
        // (вона перевіряє лише `watchdog.IsCancellationRequested`, який тут
        // `false`: скасування прийшло від ВНУТРІШНЬОГО таймера клієнта) і
        // загальний `catch (Exception)`. `RunAsync` кидав необробленим,
        // `FinishRunAsync`/`WriteCoverageAsync` не викликалися НІКОЛИ — і рядок
        // `CollectionRun` навічно лишався «Running» замість «Degraded».
        //
        // Адаптер тепер перетворює тайм-аут на `BusinessRuleException`, і
        // збирач трактує його як звичайну відмову джерела.
        var world = new World();
        world.Source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<CollectionResult>>(_ => throw new BusinessRuleException(
                "ECR-INT-0503", "PI Web API не відповів на streams/…: тайм-аут запиту."));

        // Винятку немає: тайм-аут джерела — затримка, не збій задачі.
        await world.Runner.RunAsync(
            SourceEntityId, Now.AddDays(-1), Now, world.Progress, CancellationToken.None);

        // ⛔ Головне: прогін ЗАКРИТИЙ, і саме як «Degraded». Без фіксу цього
        // виклику не було б узагалі.
        await world.Store.Received().FinishRunAsync(
            Arg.Any<long>(), "Degraded", Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        // І покриття за непрочитаний діапазон не пишеться — він мусить піти в
        // наздоганяння, а не виглядати зібраним.
        await world.Store.DidNotReceive().WriteCoverageAsync(
            Arg.Any<long>(), Arg.Any<int>(),
            Arg.Is<IReadOnlyList<TimeInterval>>(i => i.Count > 0), Arg.Any<CancellationToken>());
    }

    private static EntityFieldMap Map(int? sourceUnitId)
    {
        var map = EntityFieldMap.ToColumn(SourceEntityId, "tag", columnDefId: 7);
        map.SetUnits(sourceUnitId, TonneId);

        return map;
    }

    /// <summary>Мінімальне оточення збирача: сховище, джерело, довідник, годинник.</summary>
    private sealed class World
    {
        public World(ExternalTransport transport = ExternalTransport.PiSqlClient, TimeSpan? maxRunDuration = null)
        {
            var entity = new SourceEntity(dataSourceId: 5, "STACK-1", RegistrySourceKind.External);
            entity.Describe("Димова труба", @"\\Server\Db\Stack1");

            var dataSource = new DataSource(
                EcrCode.Create("PIAF"),
                new LocalizedText(new Dictionary<string, string> { ["uk"] = "PI AF" }),
                transport,
                "https://pi.example",
                "PiAf.Primary");

            Store.FindSourceEntityAsync(SourceEntityId, Arg.Any<CancellationToken>()).Returns(entity);
            Store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(dataSource);
            Store.GetFieldMapsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Maps);
            Store.GetCoverageAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<TimeInterval>());
            Store.StartRunAsync(
                    Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(),
                    Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns(77L);
            Store.UpsertRawPointsAsync(
                    Arg.Any<long>(), Arg.Any<int>(),
                    Arg.Any<IReadOnlyList<SourceDataPoint>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => callInfo.ArgAt<IReadOnlyList<SourceDataPoint>>(2).Count);

            Source.Transport.Returns(transport);

            Catalog.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
                new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
                {
                    ["kg"] = new(KilogramId, "kg", DimensionId: 1),
                    ["t"] = new(TonneId, "t", DimensionId: 1, FactorToBase: 1000m),
                    ["Sm3_per_h"] = new(StdCubicMetrePerHourId, "Sm3_per_h", DimensionId: 13, FactorToBase: 0.000277777777777778m),
                    ["Sm3_per_day"] = new(StdCubicMetrePerDayId, "Sm3_per_day", DimensionId: 13, FactorToBase: 0.000011574074074074m),
                },
                new Dictionary<string, int>(StringComparer.Ordinal)));

            Runner = new CollectionRunner(
                [Source],
                new SourceUnitConverter(new UnitConverter(), Catalog),
                new CatchUpPlanner(Store, new TestClock(Now)),
                Store,
                maxRunDuration);
        }

        public ICollectionStore Store { get; } = Substitute.For<ICollectionStore>();

        public IExternalDataSource Source { get; } = Substitute.For<IExternalDataSource>();

        public IUnitCatalog Catalog { get; } = Substitute.For<IUnitCatalog>();

        public IJobProgress Progress { get; } = Substitute.For<IJobProgress>();

        public List<EntityFieldMap> Maps { get; } = [];

        public CollectionRunner Runner { get; }
    }
}
