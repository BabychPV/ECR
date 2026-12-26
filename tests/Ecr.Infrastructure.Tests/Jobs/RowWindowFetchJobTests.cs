// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.cs
using System.Globalization;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// <see cref="RowWindowFetchJob"/> на РЕАЛЬНОМУ SQL Server із справжнім записом комірок
/// (HSE301 A1, FEATURE-HSE301-VIEW §4.4): вікно рядка → значення PI → комірка й провенанс.
/// </summary>
/// <remarks>
/// ⚠ Усе справжнє й зібране контейнером (патчер, <c>PatchCellsHandler</c>, автор <c>svc-integration</c>);
/// підроблене лише джерело (<see cref="FakeWindowSource"/>) і годинник. Проєкт у <c>Asia/Atyrau</c> (+05:00).
///
/// Мутаційні докази, кожен — точковою правкою задачі чи <c>RowWindowFetch</c>:
/// <list type="bullet">
/// <item>вікно в UTC без пояса проєкту — червоніє <see cref="Вікно_питається_в_UTC_з_часу_проєкту_і_значення_лягає_в_комірку"/>;</item>
/// <item>запис поза патчером / без перевірки <c>KeptManual</c> — червоніє <see cref="Ручна_правка_лишається_статус_KeptManual"/>;</item>
/// <item><c>NeedsFetch</c> завжди <c>true</c> — червоніє <see cref="Повторний_прогін_не_питає_джерело_вдруге"/>;</item>
/// <item>недійсне вікно йде до PI — червоніє <see cref="Недійсне_вікно_не_питає_джерело"/>;</item>
/// <item>прибрати <c>Supersede</c> — червоніє <see cref="NoData_пізніше_стає_Fetched_а_попередній_запис_лишається_історією"/>.</item>
/// </list>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class RowWindowFetchJobTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 1, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LocalStart = new(2026, 1, 28, 14, 9, 20);
    private static readonly DateTime LocalEnd = new(2026, 1, 28, 14, 24, 50);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Вікно_питається_в_UTC_з_часу_проєкту_і_значення_лягає_в_комірку()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(3348m));

        await RunAsync(stand, source);

        var request = Assert.Single(source.Requests);
        Assert.Equal(new DateTime(2026, 1, 28, 9, 9, 20), request.FromUtc);
        Assert.Equal(new DateTime(2026, 1, 28, 9, 24, 50), request.ToUtc);
        Assert.Equal((SourceSummaryKind.Total, "tag.total"), (request.Summary, request.SourcePath));

        // 3348 Sm3/h·с ÷ 3600 = 0.93 Sm3.
        Assert.Equal(0.93m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);

        var value = Assert.Single(await ValuesAsync(stand));
        Assert.Equal(
            (RowWindowValueStatus.Fetched, true, 0.93m, 3348m),
            (value.Status, value.IsCurrent, value.ValueTarget, value.ValueSource));
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: сутність з визначеним ID елемента — вікно питає джерело з цим ID (імена AF не унікальні); шлях
    /// іншого елемента — без ID, за іменем. Мутація: не передати <c>ElementId</c> у <c>WindowRequest</c> — червоніє тут.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Вікно_сутності_з_ID_елемента_питає_джерело_за_ID()
    {
        const string id = "6f1c0e9a-0000-4000-8000-00000000000a";
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ExecuteAsync(
            $"UPDATE ext.SourceEntity SET ExternalElementId = N'{id}', ElementIdState = 1 WHERE Id = {stand.SourceEntityId}; "
            + "UPDATE s SET SourceField = se.Code + N'|total' FROM ext.RowWindowSource s "
            + $"JOIN ext.SourceEntity se ON se.Id = s.SourceEntityId WHERE s.SourceEntityId = {stand.SourceEntityId}");
        var source = new FakeWindowSource(Result(3348m));

        await RunAsync(stand, source);

        Assert.Equal(id, Assert.Single(source.Requests).ElementId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Ручна_правка_лишається_статус_KeptManual()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, 42m));

        await RunAsync(stand, new FakeWindowSource(Result(5m)));

        Assert.Equal(42m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(RowWindowValueStatus.KeptManual, Assert.Single(await ValuesAsync(stand)).Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Недійсне_вікно_не_питає_джерело()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalEnd, LocalStart);
        var source = new FakeWindowSource(Result(5m));

        await RunAsync(stand, source);

        Assert.Empty(source.Requests);
        Assert.Equal(RowWindowValueStatus.InvalidWindow, Assert.Single(await ValuesAsync(stand)).Status);
        Assert.False((await CellsAsync(stand, "R1")).ContainsKey(stand.VolumeColumn));
    }

    /// <summary>
    /// fx-source-entity-active-toggle: сутність джерела прив'язки вимкнено з інтерфейсу — рядок не питає джерело і не пише ні
    /// значення, ні провенансу відмови (вимкнено — не збій). До правки — запит до джерела й значення в комірці.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Вимкнена_сутність_джерела_не_питається_і_нічого_не_пише()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 0 WHERE Id = {stand.SourceEntityId}");
        var source = new FakeWindowSource(Result(5m));

        await RunAsync(stand, source);

        Assert.Empty(source.Requests);
        Assert.Empty(await ValuesAsync(stand));
        Assert.False((await CellsAsync(stand, "R1")).ContainsKey(stand.VolumeColumn));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Повторний_прогін_не_питає_джерело_вдруге()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        var trigger = Substitute.For<ICalculationTrigger>();

        await RunAsync(stand, source, trigger);
        await RunAsync(stand, source, trigger);

        Assert.Single(source.Requests);
        Assert.Single(await ValuesAsync(stand));

        // Перерахунок — після запису, один раз (другий прогін нічого не записав).
        await trigger.Received(1).RequestAsync(stand.DocumentId, new PeriodKey(202601), Arg.Is<IReadOnlyCollection<int>>(m => m.Count == 1 && m.Contains(SourceDocumentChangeHook.OtherMonths)), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task NoData_пізніше_стає_Fetched_а_попередній_запис_лишається_історією()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(null, percentGood: 0m));
        var trigger = Substitute.For<ICalculationTrigger>();

        await RunAsync(stand, source, trigger);

        Assert.Equal(RowWindowValueStatus.NoData, Assert.Single(await ValuesAsync(stand)).Status);
        Assert.False((await CellsAsync(stand, "R1")).ContainsKey(stand.VolumeColumn));
        Assert.Empty(trigger.ReceivedCalls());

        // Пізні дані PI: наступний прогін знову питає (NoData у межах RefetchWithinDays).
        source.Result = Result(7m);
        await RunAsync(stand, source, trigger, now: Now.AddHours(1));

        var values = await ValuesAsync(stand);
        Assert.Equal(2, values.Count);
        Assert.Equal(
            [(RowWindowValueStatus.NoData, false), (RowWindowValueStatus.Fetched, true)],
            values.OrderBy(v => v.Id).Select(v => (v.Status, v.IsCurrent)));
        Assert.Equal(7m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        await trigger.Received(1).RequestAsync(stand.DocumentId, new PeriodKey(202601), Arg.Is<IReadOnlyCollection<int>>(m => m.Count == 1 && m.Contains(SourceDocumentChangeHook.OtherMonths)), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Закритий_період_нічого_не_питає_й_не_пише()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ExecuteAsync($"UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {stand.ProjectId} AND PeriodKey = 202601");
        var source = new FakeWindowSource(Result(5m));

        await RunAsync(stand, source);

        Assert.Empty(source.Requests);
        Assert.Empty(await ValuesAsync(stand));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task Відмова_джерела_одного_рядка_SourceError_а_решта_рядків_рахуються()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await AddRowAsync(stand, "R2", LocalStart.AddHours(1), LocalEnd.AddHours(1));
        var source = new FakeWindowSource(Result(5m))
        {
            Fail = request => request.FromUtc.Hour == 9,
        };

        await RunAsync(stand, source);

        var values = (await ValuesAsync(stand)).ToDictionary(v => v.RowKey);
        Assert.Equal((RowWindowValueStatus.SourceError, "ECR-INT-0503"), (values["R1"].Status, values["R1"].ErrorCode));
        Assert.Equal(RowWindowValueStatus.Fetched, values["R2"].Status);
        Assert.Equal(5m, (await CellsAsync(stand, "R2"))[stand.VolumeColumn].Numeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task ДжерелоКидаєHttpRequestException_РештаРядківПишеться()
    {
        // ⛔ L3-02: адаптер на останній спробі віддає СИРИЙ HttpRequestException (не EcrException).
        // До фіксу він обривав усю задачу, і R2 не записувався. Мутація: прибрати catch (Exception)
        // у RowWindowFetchJob.ReadAsync.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await AddRowAsync(stand, "R2", LocalStart.AddHours(1), LocalEnd.AddHours(1));
        var source = new FakeWindowSource(Result(5m))
        {
            Throw = request => request.FromUtc.Hour == 9 ? new HttpRequestException("connection reset") : null,
        };

        await RunAsync(stand, source);

        var values = (await ValuesAsync(stand)).ToDictionary(v => v.RowKey);
        Assert.Equal((RowWindowValueStatus.SourceError, "ECR-INT-0503"), (values["R1"].Status, values["R1"].ErrorCode));
        Assert.Equal(RowWindowValueStatus.Fetched, values["R2"].Status);
        Assert.Equal(5m, (await CellsAsync(stand, "R2"))[stand.VolumeColumn].Numeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task ПатчерВідхиляєПакет_РядкиРозводятьсяПоОдному()
    {
        // ⛔ L3-02: патчер кидає BusinessRuleException на ПАКЕТ (ECR-CELL-0422 validationBlocked),
        // бо одна з комірок не проходить. До фіксу падала вся задача; тепер — по рядку.
        // Мутація: прибрати гілку WriteOneByOneAsync у RowWindowFetchJob.WriteAsync.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await AddRowAsync(stand, "R2", LocalStart.AddHours(1), LocalEnd.AddHours(1));

        await RunAsync(
            stand,
            new FakeWindowSource(Result(5m)),
            patcher: (inner, _) => new ScriptedPatcher(inner)
            {
                Reject = cells => cells.Any(c => c.RowKey == "R1")
                    ? new BusinessRuleException("ECR-CELL-0422", "validation blocked")
                    : null,
            });

        var values = (await ValuesAsync(stand)).ToDictionary(v => v.RowKey);
        Assert.Equal((RowWindowValueStatus.SourceError, "ECR-CELL-0422"), (values["R1"].Status, values["R1"].ErrorCode));
        Assert.Equal(RowWindowValueStatus.Fetched, values["R2"].Status);
        Assert.False((await CellsAsync(stand, "R1")).ContainsKey(stand.VolumeColumn));
        Assert.Equal(5m, (await CellsAsync(stand, "R2"))[stand.VolumeColumn].Numeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "HSE301-A1")]
    public async Task ПатчерСкидаєТрекер_ПовторнеПідтягування_ОдинЧиннийЗапис()
    {
        // ⛔ L3-03: патчер ділить scoped-контекст із задачею і на гонці за рядок робить
        // ChangeTracker.Clear(). До фіксу Supersede() відчепленого запису не зберігався, і вставка
        // нового чинного падала на UX_RowWindowValue_Current. Мутація: повернути відстежуване
        // читання в LoadRowsAsync і previous.Supersede() замість ExecuteUpdateAsync.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(null, percentGood: 0m));

        await RunAsync(stand, source);

        source.Result = Result(7m);
        await RunAsync(stand, source, now: Now.AddHours(1), patcher: (inner, db) => new ScriptedPatcher(inner) { ClearTracker = db });

        var values = await ValuesAsync(stand);
        Assert.Equal(
            [(RowWindowValueStatus.NoData, false), (RowWindowValueStatus.Fetched, true)],
            values.OrderBy(v => v.Id).Select(v => (v.Status, v.IsCurrent)));
        Assert.Equal(7m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I1-02")]
    public async Task Зміна_атрибута_джерела_перечитує_закрите_вікно()
    {
        // ⛔ Аудит I1-02: те саме вікно, статус Fetched, вікно закрите — але число в комірці від іншого
        // атрибута. МУТАЦІЙНИЙ ДОКАЗ: не передавати `expected` у NeedsFetch — другого запиту немає,
        // у комірці лишається 0.93 старого атрибута.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(3348m));
        await RunAsync(stand, source);
        Assert.Equal(0.93m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);

        await ExecuteAsync(
            "UPDATE s SET SourceField = N'tag.flare2' FROM ext.RowWindowSource s "
            + $"JOIN ext.RowWindowMap m ON m.Id = s.RowWindowMapId WHERE m.TargetColumnDefId = {stand.VolumeColumn}");
        source.Result = Result(7200m);
        await RunAsync(stand, source, now: Now.AddHours(1));

        Assert.Equal(["tag.total", "tag.flare2"], source.Requests.Select(r => r.SourcePath));
        Assert.Equal(2m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        var current = Assert.Single(await ValuesAsync(stand), v => v.IsCurrent);
        Assert.Equal((RowWindowValueStatus.Fetched, "tag.flare2"), (current.Status, current.SourceField));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I1-02")]
    public async Task Селектор_без_джерела_пише_провенанс_NotApplicable_раз_а_повернення_джерела_перечитує()
    {
        // Єдине джерело стає «лише для FL-9»: рядок без селектора більше не має джерела, а в комірці —
        // число, підтягнуте з нього раніше. МУТАЦІЙНИЙ ДОКАЗ: прибрати Item.NotApplicable у FetchMapAsync —
        // чинним лишається Fetched, і провенанс каже, що число в комірці — цього рядка.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(3348m));
        await RunAsync(stand, source);

        var selectSource = "FROM ext.RowWindowSource s JOIN ext.RowWindowMap m ON m.Id = s.RowWindowMapId "
                           + $"WHERE m.TargetColumnDefId = {stand.VolumeColumn}";
        await ExecuteAsync($"UPDATE s SET SelectorValue = N'FL-9' {selectSource}");
        await RunAsync(stand, source, now: Now.AddHours(1));
        await RunAsync(stand, source, now: Now.AddHours(2));

        Assert.Single(source.Requests);
        var values = (await ValuesAsync(stand)).OrderBy(v => v.Id).ToList();
        Assert.Equal(
            [(RowWindowValueStatus.Fetched, false), (RowWindowValueStatus.NotApplicable, true)],
            values.Select(v => (v.Status, v.IsCurrent)));
        Assert.Null(values[1].ValueTarget);

        // I1-03: у комірці лишилося 0.93 джерела, якого рядок більше не має, — одна подія, не на кожен прогін.
        Assert.Equal(0.93m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Single(await StaleEventsAsync(stand));

        // Джерело знову «для всіх» — рядок перечитується, хоча вікно те саме.
        await ExecuteAsync($"UPDATE s SET SelectorValue = NULL {selectSource}");
        source.Result = Result(7200m);
        await RunAsync(stand, source, now: Now.AddHours(3));

        Assert.Equal(2, source.Requests.Count);
        Assert.Equal(2m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I1-03")]
    public async Task Зміна_вікна_на_NoData_не_лишає_число_старого_вікна_мовчки()
    {
        // ⛔ Аудит I1-03: 0.93 Sm3 за 10:00–11:00, Кінець виправили на 10:05, PI за нове вікно нічого не дав.
        // Інтеграція комірку не стирає, тож число старого вікна лишається — але вже з подією в журналі
        // покриття. МУТАЦІЙНИЙ ДОКАЗ: прибрати виклик JournalStaleAsync — подій нуль.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(3348m));
        await RunAsync(stand, source);

        await AddRowAsync(stand, "R1", LocalStart.AddMinutes(1), LocalStart.AddMinutes(6));
        source.Result = Result(null, percentGood: 0m);
        await RunAsync(stand, source, now: Now.AddHours(1));

        // Повтор NoData у межах RefetchWithinDays: чинний запис уже NoData — другої події немає.
        await RunAsync(stand, source, now: Now.AddHours(2));

        Assert.Equal(0.93m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(RowWindowValueStatus.NoData, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        var stale = Assert.Single(await StaleEventsAsync(stand));
        Assert.Equal(CollectionCoverage.SkippedNoData, stale.Status);
        Assert.Contains("\"R1\"", stale.Details, StringComparison.Ordinal);
        Assert.Contains("NoData", stale.Details, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I1-03")]
    public async Task Збій_на_повторі_того_самого_вікна_подією_про_застаріле_число_не_є()
    {
        // Те саме вікно й джерело (лише повтор): число в комірці все ще за це вікно — журнал мовчить.
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(3348m));

        // Вікно ще триває на момент читання (RetrievedAt < кінця) — наступний прогін його повторює.
        await RunAsync(stand, source, now: new DateTime(2026, 1, 28, 9, 20, 0, DateTimeKind.Utc));
        await RunAsync(
            stand,
            new FakeWindowSource(Result(5m)) { Fail = _ => true },
            now: Now);

        Assert.Equal(RowWindowValueStatus.SourceError, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        Assert.Empty(await StaleEventsAsync(stand));
    }

    /// <summary>
    /// A refresh and the job of the table take the same rows at once: the other run records its result after this one has read what is there. Both
    /// end well, and one record is the current one. Before, the later run failed on the unique index, and a refresh said "failed" with the value
    /// in the cell.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Two_runs_over_the_same_rows_leave_one_current_record(bool readBefore)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        if (readBefore)
        {
            await RunAsync(stand, new FakeWindowSource(Result(null, percentGood: 0m)));
        }

        var later = Now.AddDays(readBefore ? 1 : 0);
        await RunAsync(
            stand, new FakeWindowSource(Result(5m)), now: later,
            patcher: (inner, _) =>
            {
                var both = Substitute.For<ICellPatcher>();
                both.ApplyIntegrationAsync(
                        Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                        Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
                    .Returns(async call =>
                    {
                        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: later);
                        return await inner.ApplyIntegrationAsync(
                            (long)call[0], (long)call[1], (PeriodKey)call[2], (IReadOnlyList<IntegrationCellValue>)call[3], CancellationToken.None);
                    });
                return both;
            });

        var values = await ValuesAsync(stand);
        Assert.Equal(readBefore ? 3 : 2, values.Count);
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(values, v => v.IsCurrent).Status);
        Assert.Equal(5m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
    }

    // ── Стенд ────────────────────────────────────────────────────────────────

    private static WindowResult Result(decimal? value, decimal? percentGood = 100m)
        => new(value, null, value is null ? 0 : 4, percentGood, WindowComputedBy.Local, [], null);

    private async Task RunAsync(
        Stand stand,
        FakeWindowSource source,
        ICalculationTrigger? trigger = null,
        DateTime? now = null,
        Func<ICellPatcher, EcrDbContext, ICellPatcher>? patcher = null)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now ?? Now);

        var db = services.GetRequiredService<EcrDbContext>();
        var cellPatcher = services.GetRequiredService<ICellPatcher>();
        var job = new RowWindowFetchJob(
            db,
            [source],
            patcher?.Invoke(cellPatcher, db) ?? cellPatcher,
            services.GetRequiredService<IntegrationActor>(),
            clock,
            recalculation: trigger,
            coverage: services.GetRequiredService<ICoverageJournal>(),
            monthRouter: services.GetRequiredService<IMonthColumnRouter>());

        await job.ExecuteAsync(
            new RowWindowFetchRequest(stand.InstanceId, 202601), Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>
    /// fx-integration-approved-month: a number held back by a submitted or approved month is told with the number and the month,
    /// once; a new number is told again.
    /// </summary>
    /// <remarks>Mutation: drop the call of <c>JournalWaitingAsync</c> (no events), or its check of the previous record (three).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_number_held_back_by_an_approved_month_is_told_with_the_number_and_the_month()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var held = Substitute.For<ICellPatcher>();
        held.ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(call => new IntegrationWriteResult(0, [], SkippedApprovedMonth:
            [
                .. ((IReadOnlyList<IntegrationCellValue>)call[3]).Select(c => new ApprovedMonthSkip($"{c.RowKey}:VOL", c.Value, "202602")),
            ]));

        await RunAsync(stand, new FakeWindowSource(Result(5m)), patcher: (_, _) => held);
        await RunAsync(stand, new FakeWindowSource(Result(5m)), patcher: (_, _) => held);
        Assert.Contains("\"value\":\"5\"", Assert.Single(await EventsAsync(stand, "coverageEvents.approvedMonth")).Details, StringComparison.Ordinal);

        await RunAsync(stand, new FakeWindowSource(Result(6m)), patcher: (_, _) => held);
        var events = await EventsAsync(stand, "coverageEvents.approvedMonth");
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Contains("202602", e.Details, StringComparison.Ordinal));
    }

    /// <summary>
    /// More rows without a value than fit into one portion: the job goes on by queueing itself, reads every row once and ends.
    /// Such a row is due again at once, so without the start of the pass the first portion would be read again and again, and the
    /// rows behind it never.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Rows_that_keep_failing_beyond_one_portion_are_read_once_and_the_job_ends()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        const int rows = 5;
        for (var n = 0; n < rows; n++)
        {
            await AddRowAsync(stand, $"R{n + 1}", LocalStart.AddHours(n), LocalEnd.AddHours(n));
        }

        var source = new FakeWindowSource(Result(5m)) { Fail = _ => true };
        var queued = new Queue<object?>([new RowWindowFetchRequest(stand.InstanceId, 202601)]);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IRowWindowFetchJob>(
                Arg.Any<string>(), Arg.Do<object?>(queued.Enqueue), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("next");

        var runs = 0;
        for (; runs < 10 && queued.TryDequeue(out var payload); runs++)
        {
            await using var scope = stand.Provider.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(Now.AddSeconds(runs));
            var job = new RowWindowFetchJob(
                services.GetRequiredService<EcrDbContext>(), [source], services.GetRequiredService<ICellPatcher>(),
                services.GetRequiredService<IntegrationActor>(), clock, jobs) { RowsPerRun = 2 };

            // The queue keeps the request as JSON.
            await job.ExecuteAsync(
                System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web),
                Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        var read = source.Requests.GroupBy(r => r.FromUtc).Select(g => g.Count()).ToList();
        Assert.True(queued.Count == 0 && runs == 3, $"{runs} runs, still queued {queued.Count}, reads per row {string.Join(",", read)} of {rows} rows");
        Assert.Equal(Enumerable.Repeat(1, rows), read);
        Assert.Equal(rows, (await ValuesAsync(stand)).Count(v => v.IsCurrent && v.Status == RowWindowValueStatus.SourceError));

        // The next pass, for whatever reason it begins, asks for them again.
        await RunAsync(stand, source, now: Now.AddHours(1));
        Assert.Equal(2 * rows, source.Requests.Count);
    }

    /// <summary>
    /// A row that was changed at every attempt is asked for again by a job of its own, also when the portion belongs to a pass that has tried
    /// the row already: the request does not carry the start of that pass, or the row would count as done.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-refresh-button-and-hold")]
    public async Task A_row_changed_at_every_attempt_is_asked_for_again_without_the_start_of_the_pass()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var busy = Substitute.For<ICellPatcher>();
        busy.ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(call => new IntegrationWriteResult(
                0, [], WriteConflicts: [.. ((IReadOnlyList<IntegrationCellValue>)call[3]).Select(c => $"{c.RowKey}:VOL")]));
        var asked = new List<object?>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedDelayedAsync<IRowWindowFetchJob>(
                Arg.Any<string>(), Arg.Do<object?>(asked.Add), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("again");

        await using (var scope = stand.Provider.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(Now);
            var job = new RowWindowFetchJob(
                services.GetRequiredService<EcrDbContext>(), [new FakeWindowSource(Result(5m))], busy,
                services.GetRequiredService<IntegrationActor>(), clock, jobs);
            await job.ExecuteAsync(
                new RowWindowFetchRequest(stand.InstanceId, 202601) { TriedSince = Now.AddMinutes(-1) }, Substitute.For<IJobProgress>(),
                CancellationToken.None);
        }

        var again = Assert.IsType<RowWindowFetchRequest>(Assert.Single(asked));
        Assert.Equal((stand.InstanceId, 202601, (DateTime?)null), (again.TableInstanceId, again.PeriodKey, again.TriedSince));

        // The request does read the row again and writes it.
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: Now.AddMinutes(1));
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>Джерело з готовою відповіддю вікна; запам'ятовує запити.</summary>
    private sealed class FakeWindowSource(WindowResult result) : IExternalDataSource
    {
        public ExternalTransport Transport => ExternalTransport.PiWebApi;

        public WindowResult Result { get; set; } = result;

        public Func<WindowRequest, bool>? Fail { get; init; }

        /// <summary>Сирий виняток адаптера (не <c>EcrException</c>) — як HttpRequestException останньої спроби.</summary>
        public Func<WindowRequest, Exception?>? Throw { get; init; }

        /// <summary>What goes by while the source is being read.</summary>
        public Func<Task>? Before { get; init; }

        public List<WindowRequest> Requests { get; } = [];

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
            => throw new NotSupportedException();

        public async Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Before is not null)
            {
                await Before();
            }

            if (Fail?.Invoke(request) == true)
            {
                throw new BusinessRuleException("ECR-INT-0503", "source down");
            }

            if (Throw?.Invoke(request) is { } raw)
            {
                throw raw;
            }

            return Result;
        }
    }

    /// <summary>Справжній патчер із підставними відмовою пакета та скиданням трекера спільного контексту.</summary>
    private sealed class ScriptedPatcher(ICellPatcher inner) : ICellPatcher
    {
        public Func<IReadOnlyList<IntegrationCellValue>, Exception?>? Reject { get; init; }

        /// <summary>Контекст, трекер якого скинути після запису (як патчер на гонці CELL-0409).</summary>
        public EcrDbContext? ClearTracker { get; init; }

        public async Task<IntegrationWriteResult> ApplyIntegrationAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationCellValue> cells, CancellationToken ct)
        {
            if (Reject?.Invoke(cells) is { } error)
            {
                throw error;
            }

            var result = await inner.ApplyIntegrationAsync(documentId, tableInstanceId, periodKey, cells, ct);
            ClearTracker?.ChangeTracker.Clear();
            return result;
        }
    }

    private sealed record Stand(
        ServiceProvider Provider,
        Func<ValueTask> Cleanup,
        int ProjectId,
        long DocumentId,
        long InstanceId,
        int StartColumn,
        int EndColumn,
        int VolumeColumn,
        string VolumeCode,
        int StdCubicId,
        int PerHourId,
        int HumanId,
        int RoleId,
        int SourceEntityId = 0) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Cleanup();
    }

    private async Task<Stand> ArrangeAsync(
        RowWindowSummaryKind summary, Func<UnitIds, (int Source, int Target)> units, int? monthOfTarget = null, TableLayoutKind? layout = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic,
            layoutKind: layout ?? (monthOfTarget is null ? TableLayoutKind.PerPeriodInstance : TableLayoutKind.MonthsInColumns),
            monthColumns: monthOfTarget is null ? 0 : 12, ct: CancellationToken.None);
        if (monthOfTarget is { } other)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey(202600 + other));
        }

        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var january = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == 202601);
        january.TransitionTo(PeriodState.Open, Now);
        foreach (var later in await db.Periods.Where(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue > 202601).ToListAsync())
        {
            later.TransitionTo(PeriodState.Open, Now);
        }

        var start = new ColumnDef(chain.TableDefId, EcrCode.Create($"RS_{tag}"), Name("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(chain.TableDefId, EcrCode.Create($"RE_{tag}"), Name("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);

        var dataSource = new DataSource(
            EcrCode.Create($"A1SRC{tag}"), Name("HSE301-A1"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync(CancellationToken.None);

        var entity = new SourceEntity(dataSource.Id, $"Tag{tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync(CancellationToken.None);

        var stdCubic = await db.Units.AsNoTracking().SingleAsync(u => u.Code == "Sm3");
        var perHour = await db.Units.AsNoTracking().SingleAsync(u => u.Code == "Sm3_per_h");
        var (sourceUnit, targetUnit) = units(new UnitIds(stdCubic.Id, perHour.Id));

        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == chain.TableDefId).ToDictionaryAsync(c => c.Id);
        var volumeId = monthOfTarget is { } month ? chain.MonthColumnDefIds[month - 1] : chain.ColumnDefIds[1];

        var map = RowWindowMap.Create(columns[volumeId], columns[start.Id], columns[end.Id], null, summary, isStep: false, targetUnit);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync(CancellationToken.None);
        map.AddSource(null, entity.Id, "tag.total", sourceUnit);
        await db.SaveChangesAsync(CancellationToken.None);

        var roleId = await CreateWriterRoleAsync(db, chain.ProjectId);
        var humanId = await AddHumanAsync(db, roleId);
        var provider = BuildProvider(yearLayout: monthOfTarget is not null);

        return new Stand(
            provider,
            async () =>
            {
                // Активна сутність у спільній базі фарбувала б SourcesHealthCheck інших тестів.
                await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 0 WHERE Id = {entity.Id}");
                await ExecuteAsync($"UPDATE ext.RowWindowMap SET IsActive = 0 WHERE Id = {map.Id}");
                await RevokeAsync(roleId);
                await provider.DisposeAsync();
            },
            chain.ProjectId,
            chain.DocumentId,
            chain.TableInstanceId,
            start.Id,
            end.Id,
            volumeId,
            columns[volumeId].Code,
            stdCubic.Id,
            perHour.Id,
            humanId,
            roleId,
            entity.Id);
    }

    private sealed record UnitIds(int StdCubicId, int PerHourId);

    private ServiceProvider BuildProvider(bool yearLayout = false)
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);
        configuration[MonthColumnRouter.EnabledKey].Returns(yearLayout ? "true" : null);
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(sql.ConnectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);

        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(
            new NoHttpRequestUser(), sp.GetRequiredService<JobActorScope>()));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());

        return services.BuildServiceProvider();
    }

    /// <summary>Рядок із Початком і Кінцем — від імені інтеграції тим самим патчером.</summary>
    private async Task AddRowAsync(Stand stand, string rowKey, DateTime start, DateTime end)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);

        var result = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationRowsAsync(
            stand.DocumentId,
            stand.InstanceId,
            new PeriodKey(202601),
            [new IntegrationRowUpsert(rowKey, [
                new IntegrationRowCell(stand.StartColumn, IntegrationValue.Date(start)),
                new IntegrationRowCell(stand.EndColumn, IntegrationValue.Date(end)),
            ])],
            CancellationToken.None);
        Assert.Equal(2, result.Applied);
    }

    private async Task HumanWriteAsync(Stand stand, string rowKey, PatchCell cell)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        using var author = scope.ServiceProvider.GetRequiredService<JobActorScope>()
            .Enter(new JobActor(stand.HumanId, "human", "en", [], Guid.NewGuid().ToString("N")));

        var rows = await scope.ServiceProvider.GetRequiredService<IRowStore>()
            .GetRowsAsync(stand.InstanceId, new PeriodKey(202601), CancellationToken.None);
        var version = rows.Single(r => r.RowKey == rowKey).RowVersion;

        await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleAsync(
            new PatchCellsRequest(
                stand.InstanceId, 202601, CellChangeOrigins.UserEdit, [new PatchRow(rowKey, version, [cell])]),
            CancellationToken.None);
    }

    private static async Task<int> CreateWriterRoleAsync(EcrDbContext db, int projectId)
    {
        var role = new Role(
            EcrCode.Create($"A1{Guid.NewGuid():N}"[..16]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "A1 human writer (test)" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync(CancellationToken.None);

        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Write));

        // PT-8: запис людини вимагає Document.View у проєкті документа, як читання зрізу (svc-integration ролі не має).
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        await db.SaveChangesAsync(CancellationToken.None);

        return role.Id;
    }

    private static async Task<int> AddHumanAsync(EcrDbContext db, int roleId)
    {
        var human = new User($"human_{Guid.NewGuid():N}"[..20], "Test human", AuthProvider.Local);
        human.SetPassword("not-a-real-hash"); // CK_User_Provider: локальному — хеш.
        db.Users.Add(human);
        await db.SaveChangesAsync(CancellationToken.None);

        db.RoleAssignments.Add(new RoleAssignment(roleId, human.Id, principalSid: null));
        await db.SaveChangesAsync(CancellationToken.None);

        return human.Id;
    }

    private Task RevokeAsync(int roleId)
        => ExecuteAsync(
            $"DELETE FROM sec.ResourceGrant WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.RolePermission WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.RoleAssignment WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.Role WHERE Id = {roleId};");

    // ── Читання стану ────────────────────────────────────────────────────────

    private sealed record Stored(string? Text, decimal? Numeric, DateTime? Date, long? EntryId);

    /// <summary>Події «у комірці число попереднього вікна чи джерела» для сутності стенда.</summary>
    private Task<List<CollectionCoverage>> StaleEventsAsync(Stand stand) => EventsAsync(stand, "coverageEvents.rowWindowStale");

    private async Task<List<CollectionCoverage>> EventsAsync(Stand stand, string key)
    {
        await using var db = sql.CreateContext();
        var entities = await db.RowWindowValues.AsNoTracking()
            .Where(v => v.TableInstanceId == stand.InstanceId)
            .Select(v => v.SourceEntityId)
            .Distinct()
            .ToListAsync();

        return await db.CollectionCoverages.AsNoTracking()
            .Where(c => entities.Contains(c.SourceEntityId) && c.Details != null && c.Details.Contains(key))
            .ToListAsync();
    }

    private async Task<List<RowWindowValue>> ValuesAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return await db.RowWindowValues.AsNoTracking().Where(v => v.TableInstanceId == stand.InstanceId).ToListAsync();
    }

    private async Task<Dictionary<int, Stored>> CellsAsync(Stand stand, string rowKey)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT v.ColumnDefId, v.ValueString, v.ValueNumeric, v.ValueDate, v.ValueRegistryEntryId "
            + "FROM doc.CellValue v JOIN doc.TableRow r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
            + "WHERE r.TableInstanceId = @instance AND r.RowKey = @rowKey";
        command.Parameters.AddWithValue("@instance", stand.InstanceId);
        command.Parameters.AddWithValue("@rowKey", rowKey);
        await using var reader = await command.ExecuteReaderAsync();

        var result = new Dictionary<int, Stored>();
        while (await reader.ReadAsync())
        {
            result[reader.GetInt32(0)] = new Stored(
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetDecimal(2),
                reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture));
        }

        return result;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary><c>Ecr.Api.Auth.CurrentUser</c> поза HTTP-запитом: анонімний.</summary>
    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId
            => throw new InvalidOperationException("ICurrentUser використано поза запитом: HttpContext немає.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
