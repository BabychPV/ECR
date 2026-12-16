using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query (план «вікно проєкту» §4 п. 3, 5, 6): стан потоку, який бачить адміністратор, — «діапазон змінився»
/// рахується тим самим підписом, що пише синк, а режим читання запиту й попередження про <c>@Modified</c> видно одразу після
/// збереження (з конфігурації, без синку).
/// </summary>
/// <remarks>
/// Мутації (докази): підпис служби без мітки UTC і відбитка (як до правки) — «змінився» істина одразу після синку; без
/// приміток режиму — червоніють перевірки повідомлення стану й кроку «Джерело».
/// </remarks>
public sealed class CalcSubjectStreamStatusTests
{
    private const int UserId = 3;
    private const int Id = 11;
    private const string Query = "SELECT ID AS EFID, StartTime, Modified FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";

    private static readonly CalcSubjectProjectLink Project = new(
        1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);

    private static readonly TimeZoneInfo Client = TimeZoneInfo.CreateCustomTimeZone("Test +2", TimeSpan.FromHours(2), "Test +2", "Test +2");

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public async Task Діапазон_не_змінився_коли_стан_записано_підписом_синку()
    {
        var (service, sync, view) = Create(Query);
        view.DriverZone = Client; // транспорт із міткою UTC: до правки «змінився» було істиною завжди
        var setup = await SyncSignature.ForAsync(Config(Query), [view], [view], default);
        var signature = setup.Signature(SyncRange.Union([Project]));
        Assert.Contains(CalcSubjectSyncHandler.UtcWatermarkMark + SyncSignature.ConfigMark, signature, StringComparison.Ordinal);
        State(sync, signature);

        Assert.False((await service.SyncStateAsync(Id, default)).RangeChanged);

        // Незавершений помісячний синк того самого підпису — не зміна.
        State(sync, new SyncProgress(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), null).ToSignature(signature));
        Assert.False((await service.SyncStateAsync(Id, default)).RangeChanged);

        // Підпис старого формату (без відбитка) і підпис іншої конфігурації — наступний синк читатиме повністю.
        State(sync, SyncRange.Signature(SyncRange.Union([Project])) + CalcSubjectSyncHandler.UtcWatermarkMark);
        Assert.True((await service.SyncStateAsync(Id, default)).RangeChanged);
        view.Overrides.Add(RunCalcSubjectHandler.QueryKeyPrefix + "S_A");
        State(sync, signature);
        Assert.True((await service.SyncStateAsync(Id, default)).RangeChanged);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-4")]
    public async Task Режим_читання_запиту_і_попередження_про_Modified_видно_в_стані_до_синку()
    {
        var (service, sync, view) = Create(Query);

        var never = await service.SyncStateAsync(Id, default);
        var chain = await service.PipelineAsync(Id, default);

        Assert.Equal("Never", never.LastStatus);
        Assert.Equal(StreamQueryMode.MonthlyNote, never.Message); // ✎ integ-pi-sync-live-load: помісячно — без попередження про @Modified
        Assert.Equal(never.Message, chain.Steps.Single(s => s.Step == "source").Message);

        // Після синку — примітки конфігурації перед повідомленням синку.
        State(sync, "sig", "3 rows unchanged");
        Assert.Equal(
            StreamQueryMode.MonthlyNote + "; 3 rows unchanged",
            (await service.SyncStateAsync(Id, default)).Message);

        // Перевизначення на сервері — цілими інтервалами; про @Modified перевизначеного тексту нічого не відомо.
        view.Overrides.Add(RunCalcSubjectHandler.QueryKeyPrefix + "S_A");
        var overridden = StreamQueryMode.WholeNote + " (" + StreamQueryMode.OverriddenReason + "); 3 rows unchanged";
        Assert.Equal(overridden, (await service.SyncStateAsync(Id, default)).Message);
        Assert.Equal(overridden, (await service.PipelineAsync(Id, default)).Steps.Single(s => s.Step == "source").Message);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    [InlineData(null, null)]
    [InlineData(Query + " AND Modified >= @Modified", StreamQueryMode.MonthlyNote)]
    [InlineData("SELECT TOP 10 ID AS EFID, StartTime, Modified FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified",
        StreamQueryMode.WholeNote + " (" + StreamQueryMode.UnsafeReason + ")")]
    public async Task Ділимість_запиту_в_стані_потоку(string? query, string? expected)
    {
        var (service, _, _) = Create(query);

        Assert.Equal(expected, (await service.SyncStateAsync(Id, default)).Message);
        Assert.Equal(expected, (await service.PipelineAsync(Id, default)).Steps.Single(s => s.Step == "source").Message);
    }

    /// <summary>
    /// ✎ project-window (етап 4c, рішення 14-D): стан потоку рахує діапазон так само, як синк, — без архівного проєкту під
    /// новими правилами; інакше підпис стану ніколи не збігався б із чинним. Під старими правилами архівний проєкт у
    /// діапазоні, як доти.
    /// </summary>
    /// <remarks>Мутація (локально): діапазон стану з усіх прив'язок — червоний випадок <c>true</c>.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Діапазон_стану_той_самий_що_читає_синк_без_архівного_проєкту_під_новими_правилами(bool enforced)
    {
        var archived = new CalcSubjectProjectLink(2, "P24", new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), "UTC", 0, 0, 0, [])
        {
            Enforced = enforced,
            Archived = true,
        };
        var (service, sync, view) = Create(Query, [archived, Project]);
        var setup = await SyncSignature.ForAsync(Config(Query), [view], [view], default);
        IReadOnlyList<CalcSubjectProjectLink> read = enforced ? [Project] : [archived, Project];
        State(sync, setup.Signature(SyncRange.Union(read)));

        Assert.False((await service.SyncStateAsync(Id, default)).RangeChanged);
    }

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5): під новими правилами стан потоку показує рядки «без проєкту» (місяць без власника
    /// або власник — чернетка), заморожені місяці (погоджені, вікно закрите) й відкладені зміни. Під старими правилами цих
    /// кроків у відповіді немає зовсім — як доти.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): кроки без огляду на <c>Enforced</c> — червоний випадок «старі правила»; лічити рядки чернетки як
    /// рядки проєкту — червоне <c>withoutProject</c>; заморожене лише за погодженими — червоне <c>frozenPeriods</c>.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Кроки_вікна_проєкту_в_стані_потоку_лише_під_новими_правилами(bool enforced)
    {
        // 2025 — вікно закрите; 2026 — чернетка; 2027 і далі — проєкту немає.
        var closed = new CalcSubjectProjectLink(2, "P25", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "UTC", 0, 0, 0, [])
        {
            Enforced = enforced,
            WindowEndsAtUtc = DateTime.MinValue,
        };
        var draft = Project with { Enforced = enforced, Draft = true };
        var (service, sync, _) = Create(Query, [closed, draft]);
        sync.ListRowHeadsAsync(Id, Arg.Any<CancellationToken>()).Returns(
        [
            Head("A", 202505), Head("B", 202505), Head("C", 202506),   // заморожені вікном
            Head("D", 202603), Head("E", 202603),                      // чернетка — без проєкту
            Head("F", 202701),                                         // поза проєктами — без проєкту
        ]);
        sync.ApprovedPeriodsAsync(Id, Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 202603 });
        sync.OpenStreamIssueCountAsync(Id, Arg.Any<CancellationToken>()).Returns(4);

        var steps = (await service.PipelineAsync(Id, default)).Steps;

        if (!enforced)
        {
            Assert.DoesNotContain(steps, s => s.Step is "withoutProject" or "frozenPeriods" or "deferredChanges");
            return;
        }

        Assert.Equal(3, steps.Single(s => s.Step == "withoutProject").Count);
        Assert.Equal(3, steps.Single(s => s.Step == "frozenPeriods").Count);   // 202505, 202506 (вікно) і 202603 (погоджено)
        Assert.Equal(4, steps.Single(s => s.Step == "deferredChanges").Count);
    }

    /// <summary>
    /// ✎ project-window (етап 4d, рішення людини 13.12): довідковий потік (без методології потоку й правил методології рядка)
    /// у звітах завжди — його рядки «без проєкту» стан потоку не лічить.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Довідковий_потік_рядків_без_проєкту_не_має()
    {
        var (service, sync, _) = Create(Query, [Project with { Enforced = true, Draft = true }], methodologyId: null);
        sync.ListRowHeadsAsync(Id, Arg.Any<CancellationToken>()).Returns([Head("D", 202603), Head("F", 202701)]);

        var steps = (await service.PipelineAsync(Id, default)).Steps;

        Assert.Equal(0, steps.Single(s => s.Step == "withoutProject").Count);
    }

    private static CalcSubjectRowHead Head(string key, int periodKey)
        => new(key, key, new DateTime(periodKey / 100, periodKey % 100, 5, 0, 0, 0, DateTimeKind.Utc), periodKey, "x");

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-2): повідомлення стану синку, записане конвертом ключа каталогу, стан потоку і крок «Джерело»
    /// віддають мовою читача; старий готовий текст — як є.
    /// </summary>
    /// <remarks>Мутація: без резолву конверта — у стані сирий JSON, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Повідомлення_синку_ключем_каталогу_мовою_читача()
    {
        var strings = Substitute.For<IUiStringCatalog>();
        strings.GetScopedAsync("en", Arg.Any<UiStringScope>(), Arg.Any<CancellationToken>()).Returns(new UiStringCatalog(
            "en", 1, new Dictionary<string, string>(StringComparer.Ordinal) { ["extcalc.syncTimeout.resume"] = "Month {from} timed out" }));
        var (service, sync, _) = Create(Query, strings: strings);
        var envelope = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "extcalc.syncTimeout.resume", new Dictionary<string, string> { ["from"] = "2026-05-01 00:00" }));
        State(sync, "sig", envelope);

        var state = await service.SyncStateAsync(Id, default);
        var pipeline = await service.PipelineAsync(Id, default);

        Assert.Contains("Month 2026-05-01 00:00 timed out", state.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("extcalc.", state.Message, StringComparison.Ordinal);
        Assert.Contains("Month 2026-05-01 00:00 timed out", pipeline.Steps.Single(s => s.Step == "source").Message, StringComparison.Ordinal);

        State(sync, "sig", "plain text");
        Assert.Contains("plain text", (await service.SyncStateAsync(Id, default)).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-3; live b71: два «Синхронізувати» — два 202 і друга задача синку після першої): поки синк потоку чекає
    /// чи виконується, повторне «Синхронізувати» повертає ТУ САМУ задачу, нову не ставить.
    /// </summary>
    /// <remarks>Мутація: без пошуку активної задачі — друга постановка, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Повторна_синхронізація_повертає_активну_задачу()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.FindActiveAsync<ICalcSubjectSyncJob>(CalcSubjectSyncHandler.TargetKey(Id), Arg.Any<CancellationToken>()).Returns("job-running");
        var (service, _, _) = Create(Query, jobs: jobs, write: true);

        Assert.Equal("job-running", await service.StartSyncAsync(Id, default));
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectSyncJob>(default!, default, default, default);

        jobs.FindActiveAsync<ICalcSubjectSyncJob>(CalcSubjectSyncHandler.TargetKey(Id), Arg.Any<CancellationToken>()).Returns((string?)null);
        jobs.EnqueueCoalescedAsync<ICalcSubjectSyncJob>(CalcSubjectSyncHandler.TargetKey(Id), Arg.Any<object?>(), Arg.Any<CancellationToken>(), UserId)
            .Returns("job-new");
        Assert.Equal("job-new", await service.StartSyncAsync(Id, default));
    }

    /// <summary>
    /// fx-source-entity-active-toggle (огляд #1280, LOW): «Прочитати зараз» для потоку вимкненої сутності відмовляє одразу (409 з
    /// причиною), а не ставить задачу, що впаде пізніше.
    /// </summary>
    /// <remarks>Мутація: прибрати перевірку в <c>StartSyncAsync</c> — задача ставиться, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Синхронізація_потоку_вимкненої_сутності_відмовляє_до_постановки()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var (service, sync, _) = Create(Query, jobs: jobs, write: true);
        sync.FindStreamAsync(Id, Arg.Any<CancellationToken>()).Returns(Config(Query) with { SourceEntityActive = false });

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.StartSyncAsync(Id, default));

        Assert.Equal(CalcSubjectSyncHandler.SourceEntityInactiveKey, refused.Details!["messageKey"]);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectSyncJob>(default!, default, default, default);
    }

    private static void State(ICalcSubjectSyncStore sync, string signature, string? message = null)
        => sync.FindSyncStateAsync(Id, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, null, null, null, "Succeeded", 0, 0, 0, 0, 0, message));

    private static CalcSubjectStreamConfig Config(string? query)
        => new(
            new CalcSubjectInfo(
                Id, "S_A", "Stream A", 2, "SRC", ExternalTransport.PiSqlClient, query ?? string.Empty, ["EFID"], "StartTime", 4, "M",
                CalcSubjectGrain.Event, null, true) { SourceEntityId = 9 },
            "V",
            new CalcSubjectStreamSettings(9, "EFID", "Modified", "StartTime", null, null, null, CalcSubjectUnpackKind.None, null, null, false, null),
            [],
            [Project]);

    private static (CalcSubjectStreamService Service, ICalcSubjectSyncStore Sync, FakeView View) Create(
        string? query, IReadOnlyList<CalcSubjectProjectLink>? links = null, IUiStringCatalog? strings = null,
        IBackgroundJobScheduler? jobs = null, bool write = false, int? methodologyId = 4)
    {
        var admin = Substitute.For<ICalcSubjectStreamAdminStore>();
        admin.FindViewAsync(2, 9, Arg.Any<CancellationToken>()).Returns((ExternalTransport.PiSqlClient, "V"));
        admin.LoadAsync(Id, Arg.Any<CancellationToken>()).Returns(new CalcSubjectStreamDto(
            Id, "S_A", "Stream A", 2, 9, ["EFID"], "StartTime", methodologyId, "Event", true, "EFID", "Modified", "StartTime", null, null, null,
            "None", null, null, false, null, [], [], [], [], [], query));
        admin.ProjectsAsync(Id, Arg.Any<CancellationToken>()).Returns(links ?? [Project]);
        admin.ReadAllRowsAsync(Id, Arg.Any<CancellationToken>()).Returns([]);
        admin.PeriodCountsAsync(Id, Arg.Any<CancellationToken>()).Returns(new CalcSubjectPeriodCounts(0, 0, 0, 0, 0));
        var sync = Substitute.For<ICalcSubjectSyncStore>();
        sync.FindStreamAsync(Id, Arg.Any<CancellationToken>()).Returns(Config(query));

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(write
                ? new AccessBuilder { UserId = UserId }.Permission(CalcSubjectService.ViewPermission).Permission(CalcSubjectStreamService.ManagePermission).Permission(CalcSubjectStreamService.SourceBindingPermission).Build()
                : new AccessBuilder { UserId = UserId }.Permission(CalcSubjectService.ViewPermission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        user.Language.Returns("en");
        var view = new FakeView();
        var service = new CalcSubjectStreamService(
            admin, sync, [view], [view], access, user, jobs ?? Substitute.For<IBackgroundJobScheduler>(), Substitute.For<IClock>(),
            strings: strings);
        return (service, sync, view);
    }

    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public TimeZoneInfo? DriverZone { get; set; }

        public string DefaultRangeColumn => "StartTime";

        public HashSet<string> Overrides { get; } = new(StringComparer.Ordinal);

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
            => throw new NotSupportedException();

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "VIEW " + view;

        public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(Overrides.Contains(queryKey));
    }
}
