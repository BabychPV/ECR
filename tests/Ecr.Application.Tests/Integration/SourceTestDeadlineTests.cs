// tests/Ecr.Application.Tests/Integration/SourceTestDeadlineTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// Дефект 2026-12-09 source-test-hang, AC-0: адаптер, що ІГНОРУЄ токен і висить (так поводився драйвер PI SQL Client
/// після обриву VPN — ~11 хв), не тримає перевірку з'єднання довше за <c>Sources:TestTimeoutSeconds</c>.
/// </summary>
/// <remarks>
/// ⚠ Детерміновано: дедлайн — на керованому годиннику (<see cref="ManualTimeProvider"/>), «10 хвилин» адаптера — це
/// задача, що не завершиться ніколи, доки тест її не відпустить. Справжнього очікування немає.
/// <para>
/// Мутації (кожна збирається): прибрати <c>WaitAsync</c> у <c>WithDeadlineAsync</c> (лишити лише токен) — червоніють
/// обидва «висить» тести (перевірка не повертається); перенести <c>gate.End</c> у продовження проби — червоніє «замок
/// знято»; прибрати <c>timedOut</c> із журналу — червоніє журнал; викликати пробу на потоці виклику без <c>Task.Run</c>
/// — червоніють обидва «блокує потік» тести (рев'ю #1084).
/// </para>
/// </remarks>
public sealed class SourceTestDeadlineTests
{
    private const int SourceId = 5;
    private const string SqlEndpoint = "Server=flert;Database=Vol";

    // ✎ SRC-1: адреса PI SQL Client без Driver={PI SQL Client} (чи DSN з білого списку) відхиляється політикою ще до проби.
    private const string PiEndpoint = "Driver={PI SQL Client};Server=pi";

    /// <summary>Запобіжник тесту: перевірка, що вже мала повернутися, не висить тест довше.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    private readonly IDataSourceStore _store = Substitute.For<IDataSourceStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly List<SecurityEventRecord> _events = [];
    private readonly SourceProbeGate _gate = new();
    private readonly ManualTimeProvider _time = new();
    private readonly TestClock _clock = new(new DateTime(2026, 12, 9, 9, 27, 47, DateTimeKind.Utc));

    public SourceTestDeadlineTests()
    {
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Integration.Manage").Build());
        _store.CountUsageAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DataSourceUsage(0, 0));
        _audit.WriteSecurityEventAsync(Arg.Do<SecurityEventRecord>(_events.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    private SourceTestPolicy Policy => new(TimeSpan.FromSeconds(SourceTestPolicy.DefaultTimeoutSeconds)) { Time = _time };

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public void Типовий_дедлайн_90_с_і_ключ_конфігурації()
    {
        Assert.Equal(TimeSpan.FromSeconds(90), SourceTestPolicy.Default.Timeout);
        Assert.Equal("Sources:TestTimeoutSeconds", SourceTestPolicy.TimeoutSecondsKey);
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task AC0_перевірка_за_id_повертає_тайм_аут_за_дедлайном_хоча_адаптер_висить()
    {
        Stored();
        var adapter = new HangingAdapter();
        var handler = ById(adapter);

        var probing = handler.HandleAsync(SourceId, CancellationToken.None);
        await adapter.Entered.Task.WaitAsync(HangGuard);

        // До дедлайну — ще чекаємо (89 с 999… мс).
        _time.Advance(Policy.Timeout - TimeSpan.FromTicks(1));
        Assert.False(probing.IsCompleted);

        // ⛔ Було (DataSourceHandlers.cs: `await ProbeAsync(source, ct)` без дедлайну): тут висіло, доки адаптер
        // не відпустять, — WaitAsync(HangGuard) падав TimeoutException.
        _time.Advance(TimeSpan.FromTicks(1));
        var result = await probing.WaitAsync(HangGuard);

        Assert.False(result.Ok);
        Assert.Equal("timeout", result.Error);
        Assert.Equal("integration.test.timeout", result.MessageKey);
        Assert.Equal(90, result.TimeoutSeconds);

        // Адаптер так і не повернувся — і не мусив: дедлайн діє поверх нього.
        Assert.False(adapter.Release.Task.IsCompleted);

        // ⛔ Замок знято одразу: друга перевірка того самого джерела — не 409.
        Assert.True(_gate.TryBegin(SourceId));
        _gate.End(SourceId);

        var details = Single();
        Assert.False(details.GetProperty("ok").GetBoolean());
        Assert.True(details.GetProperty("timedOut").GetBoolean());
        Assert.False(details.TryGetProperty("reason", out _));

        // Сирота відпущена — виняток спостережено, тест не лишає висячої задачі.
        adapter.Release.SetResult();
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task AC0_друга_перевірка_після_тайм_ауту_і_завершення_сироти_проходить_а_не_дає_409()
    {
        Stored();
        var hanging = new HangingAdapter();

        var first = ById(hanging).HandleAsync(SourceId, CancellationToken.None);
        await hanging.Entered.Task.WaitAsync(HangGuard);
        _time.Advance(Policy.Timeout);
        Assert.Equal("timeout", (await first.WaitAsync(HangGuard)).Error);

        // Мережа повернулась і драйвер відпустив сироту: наступна перевірка тим самим замком проходить.
        hanging.Release.SetResult();
        await WaitProbeSlotFreeAsync(TestDataSourceConnectionHandler.ProbeKey(_stored!));
        var second = await ById(new AnsweringAdapter()).HandleAsync(SourceId, CancellationToken.None).WaitAsync(HangGuard);

        Assert.True(second.Ok);
        Assert.Null(second.TimeoutSeconds);
    }

    [Fact]
    [Trait("Defect", "fx-source-test-orphans")]
    public async Task AC1_поки_сирота_висить_повторна_перевірка_за_id_одразу_тайм_аут_без_нової_проби()
    {
        Stored();
        var hanging = new HangingAdapter();

        var first = ById(hanging).HandleAsync(SourceId, CancellationToken.None);
        await hanging.Entered.Task.WaitAsync(HangGuard);
        _time.Advance(Policy.Timeout);
        Assert.Equal("timeout", (await first.WaitAsync(HangGuard)).Error);

        // ⛔ Було (#1084): друга перевірка стартувала ще одну пробу — ще одне ODBC-з'єднання поруч із повислим.
        var answering = new AnsweringAdapter();
        var second = await ById(answering).HandleAsync(SourceId, CancellationToken.None).WaitAsync(HangGuard);

        Assert.False(second.Ok);
        Assert.Equal("timeout", second.Error);
        Assert.Equal(90, second.TimeoutSeconds);
        Assert.Equal(0, answering.Calls);
        Assert.True(JsonDocument.Parse(_events[1].DetailsJson ?? "{}").RootElement.GetProperty("timedOut").GetBoolean());

        // Сирота завершилась — слот звільнено, проба знову доходить до адаптера.
        hanging.Release.SetResult();
        await WaitProbeSlotFreeAsync(TestDataSourceConnectionHandler.ProbeKey(_stored!));
        var third = await ById(answering).HandleAsync(SourceId, CancellationToken.None).WaitAsync(HangGuard);

        Assert.True(third.Ok);
        Assert.Equal(1, answering.Calls);
    }

    [Fact]
    [Trait("Defect", "fx-source-test-orphans")]
    public async Task AC1_поки_сирота_з_форми_висить_повторна_перевірка_цілі_не_робить_нової_спроби_входу()
    {
        var probe = new HangingProbe();
        var handler = FromForm(probe);
        var form = new DataSourceFormTest(
            null, ExternalTransport.Sql, SqlEndpoint, null, null, SourceAuthMode.Windows, null, null);

        var first = handler.HandleAsync(form, CancellationToken.None);
        await probe.Entered.Task.WaitAsync(HangGuard);
        _time.Advance(Policy.Timeout);
        Assert.Equal("timeout", (await first.WaitAsync(HangGuard)).Error);

        var again = await handler.HandleAsync(form, CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal("integration.test.timeout", again.MessageKey);
        Assert.Equal(1, probe.Calls);
        probe.Release.SetResult();
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task AC0_перевірка_з_форми_повертає_тайм_аут_за_дедлайном_і_знімає_замок_цілі()
    {
        var probe = new HangingProbe();
        var handler = FromForm(probe);
        var form = new DataSourceFormTest(
            null, ExternalTransport.Sql, SqlEndpoint, null, null, SourceAuthMode.Windows, null, null);

        var probing = handler.HandleAsync(form, CancellationToken.None);
        await probe.Entered.Task.WaitAsync(HangGuard);

        _time.Advance(Policy.Timeout - TimeSpan.FromTicks(1));
        Assert.False(probing.IsCompleted);

        // ⛔ Було (TestDataSourceFormHandler.cs: `await probe.ProbeAsync(spec, resolved, ct)` без дедлайну): висіло.
        _time.Advance(TimeSpan.FromTicks(1));
        var result = await probing.WaitAsync(HangGuard);

        Assert.Equal("integration.test.timeout", result.MessageKey);
        Assert.Equal(90, result.TimeoutSeconds);

        // Ворота цілі звільнено: ще одна перевірка тієї ж цілі не дає 409 (а тайм-аут — сирота ще висить, AC-1).
        var gateKey = "9|" + TestDataSourceFormHandler.Fingerprint(ExternalTransport.Sql, SqlEndpoint, null, null);
        Assert.True(_gate.TryBegin(gateKey));
        _gate.End(gateKey);
        var again = await handler.HandleAsync(form, CancellationToken.None).WaitAsync(HangGuard);
        Assert.Equal("timeout", again.Error);

        var details = JsonDocument.Parse(_events[0].DetailsJson ?? "{}").RootElement;
        Assert.True(details.GetProperty("timedOut").GetBoolean());
        Assert.False(details.TryGetProperty("reason", out _));
        probe.Release.SetResult();
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task Скасування_запиту_клієнтом_не_є_тайм_аутом_але_замок_теж_знімає()
    {
        Stored();
        var adapter = new HangingAdapter();
        using var request = new CancellationTokenSource();

        var probing = ById(adapter).HandleAsync(SourceId, request.Token);
        await adapter.Entered.Task.WaitAsync(HangGuard);
        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probing.WaitAsync(HangGuard));
        Assert.True(_gate.TryBegin(SourceId));

        // ⛔ fx-source-test-orphans AC-2: перервана клієнтом перевірка теж лишає слід — cancelled, а не timedOut.
        var details = Single();
        Assert.True(details.GetProperty("cancelled").GetBoolean());
        Assert.False(details.GetProperty("timedOut").GetBoolean());
        Assert.False(details.GetProperty("ok").GetBoolean());
        adapter.Release.SetResult();
    }

    [Fact]
    [Trait("Defect", "fx-source-test-orphans")]
    public async Task AC2_скасування_перевірки_з_форми_теж_пише_журнал_безпеки()
    {
        var probe = new HangingProbe();
        using var request = new CancellationTokenSource();
        var form = new DataSourceFormTest(
            null, ExternalTransport.Sql, SqlEndpoint, null, null, SourceAuthMode.Windows, null, null);

        var probing = FromForm(probe).HandleAsync(form, request.Token);
        await probe.Entered.Task.WaitAsync(HangGuard);
        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probing.WaitAsync(HangGuard));
        var details = Single();
        Assert.True(details.GetProperty("cancelled").GetBoolean());
        Assert.True(details.GetProperty("unsaved").GetBoolean());
        Assert.False(details.TryGetProperty("reason", out _));
        probe.Release.SetResult();
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task AC0_за_id_дедлайн_діє_і_коли_драйвер_блокує_потік_до_першого_await()
    {
        // Рев'ю #1084: OdbcConnection.OpenAsync — це блокуючий Open(); повислий драйвер тримає потік ДО першого await.
        Stored();
        using var adapter = new BlockingAdapter();
        var handler = ById(adapter);

        // Тест сам не блокується: виклик — з пулу; без Task.Run у WithDeadlineAsync проба тримала б і цей потік,
        // WaitAsync не досягався б, і дедлайн нічого не міняв би (WaitAsync(HangGuard) нижче — TimeoutException).
        var probing = Task.Run(() => handler.HandleAsync(SourceId, CancellationToken.None));
        try
        {
            await adapter.Entered.Task.WaitAsync(HangGuard);
            _time.Advance(Policy.Timeout);

            var result = await probing.WaitAsync(HangGuard);

            Assert.Equal("timeout", result.Error);
            Assert.Equal(90, result.TimeoutSeconds);
            Assert.True(_gate.TryBegin(SourceId));
            _gate.End(SourceId);
            Assert.True(Single().GetProperty("timedOut").GetBoolean());
        }
        finally
        {
            adapter.Release.Set();
        }
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task AC0_з_форми_дедлайн_діє_і_коли_драйвер_блокує_потік_до_першого_await()
    {
        using var probe = new BlockingProbe();
        var handler = FromForm(probe);
        var form = new DataSourceFormTest(
            null, ExternalTransport.Sql, SqlEndpoint, null, null, SourceAuthMode.Windows, null, null);

        var probing = Task.Run(() => handler.HandleAsync(form, CancellationToken.None));
        try
        {
            await probe.Entered.Task.WaitAsync(HangGuard);
            _time.Advance(Policy.Timeout);

            var result = await probing.WaitAsync(HangGuard);

            Assert.Equal("integration.test.timeout", result.MessageKey);
            Assert.Equal(90, result.TimeoutSeconds);
        }
        finally
        {
            probe.Release.Set();
        }
    }

    [Fact]
    [Trait("Defect", "fx-source-test-orphans")]
    public async Task L1092_сирота_старша_за_два_дедлайни_слот_не_тримає_нова_проба_доходить_до_адаптера()
    {
        // L-рев'ю #1092: драйвер, що не повертається НІКОЛИ, тримав слот до перезапуску — перевірка назавжди «тайм-аут».
        // Мутація: у TryBeginProbe прибрати відбір застарілого слота (лише `return null`) → третя перевірка «timeout».
        Stored();
        var hanging = new HangingAdapter();

        var first = ById(hanging).HandleAsync(SourceId, CancellationToken.None);
        await hanging.Entered.Task.WaitAsync(HangGuard);
        _time.Advance(Policy.Timeout);
        Assert.Equal("timeout", (await first.WaitAsync(HangGuard)).Error);

        // Ще до межі сироти (2 дедлайни) — одразу тайм-аут, адаптер не чіпаємо.
        _time.Advance(Policy.Timeout - TimeSpan.FromTicks(1));
        var answering = new AnsweringAdapter();
        Assert.Equal("timeout", (await ById(answering).HandleAsync(SourceId, CancellationToken.None).WaitAsync(HangGuard)).Error);
        Assert.Equal(0, answering.Calls);

        // Межа досягнута: слот відібрано, драйвер так і не повернувся — нова проба йде.
        _time.Advance(TimeSpan.FromTicks(1));
        var third = await ById(answering).HandleAsync(SourceId, CancellationToken.None).WaitAsync(HangGuard);

        Assert.True(third.Ok);
        Assert.Equal(1, answering.Calls);
        hanging.Release.SetResult();
    }

    [Fact]
    [Trait("Defect", "fx-source-test-orphans")]
    public void L1092_оренда_сироти_після_відбору_не_звільняє_слот_нової_проби()
    {
        // Мутація: EndProbe через TryRemove(key) без оренди → пізня сирота звільняє слот нової проби, тест червоний.
        var max = TimeSpan.FromSeconds(180);
        var orphan = _gate.TryBeginProbe("target:x", _time, max, out var none);
        Assert.NotNull(orphan);
        Assert.Null(none);
        Assert.Null(_gate.TryBeginProbe("target:x", _time, max, out _));

        _time.Advance(max);
        var fresh = _gate.TryBeginProbe("target:x", _time, max, out var reclaimed);
        Assert.NotNull(fresh);
        Assert.Equal(max, reclaimed);

        _gate.EndProbe("target:x", orphan);
        Assert.Null(_gate.TryBeginProbe("target:x", _time, max, out _));

        _gate.EndProbe("target:x", fresh);
        Assert.NotNull(_gate.TryBeginProbe("target:x", _time, max, out _));
    }

    [Fact]
    [Trait("Defect", "fx-source-test-orphans")]
    public async Task L1092_збережене_джерело_і_форма_до_тієї_ж_цілі_ділять_один_слот_проби()
    {
        // L-рев'ю #1092: ключі "source:{id}" і "target:{відбиток}" давали дві одночасні проби однієї цілі.
        // Мутація: ProbeKey(source) → "source:" + Id → форма доходить до проби (probe.Calls == 1), тест червоний.
        Stored();
        var hanging = new HangingAdapter();
        var first = ById(hanging).HandleAsync(SourceId, CancellationToken.None);
        await hanging.Entered.Task.WaitAsync(HangGuard);
        _time.Advance(Policy.Timeout);
        Assert.Equal("timeout", (await first.WaitAsync(HangGuard)).Error);

        var probe = new HangingProbe { Transport = ExternalTransport.PiSqlClient };
        var form = new DataSourceFormTest(
            null, ExternalTransport.PiSqlClient, "Driver={PI SQL Client};Server=PI", null, null, SourceAuthMode.Windows, null, null);
        var fromForm = await FromForm(probe).HandleAsync(form, CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal("timeout", fromForm.Error);
        Assert.Equal(0, probe.Calls);
        Assert.Equal(
            TestDataSourceFormHandler.ProbeKey(
                TestDataSourceFormHandler.Fingerprint(ExternalTransport.PiSqlClient, PiEndpoint, null, null)),
            TestDataSourceConnectionHandler.ProbeKey(_stored!));
        hanging.Release.SetResult();
        probe.Release.SetResult();
    }

    /// <summary>Сирота звільняє слот у продовженні — дочікуємося його, а не вгадуємо паузою.</summary>
    private async Task WaitProbeSlotFreeAsync(string probeKey)
    {
        var until = DateTime.UtcNow + HangGuard;
        ProbeLease? lease;
        while ((lease = _gate.TryBeginProbe(probeKey, _time, TimeSpan.MaxValue, out _)) is null)
        {
            Assert.True(DateTime.UtcNow < until, "Слот проби не звільнився після завершення сироти.");
            await Task.Delay(5);
        }

        _gate.EndProbe(probeKey, lease);
    }

    private JsonElement Single()
        => JsonDocument.Parse(Assert.Single(_events).DetailsJson ?? "{}").RootElement;

    private TestDataSourceConnectionHandler ById(IExternalDataSource adapter)
        => new(
            _store, [adapter], _gate, _access, _audit, _user, _clock,
            Substitute.For<ILogger<TestDataSourceConnectionHandler>>(), Policy);

    private TestDataSourceFormHandler FromForm(IExternalConnectionProbe probe)
        => new(
            _store, [probe],
            new SaveDataSourceHandler(
                _store, Substitute.For<ISecretProvider>(), _access, Substitute.For<IUnitOfWork>(), _audit, _user, _clock),
            _gate, new SourceTargetLockout(), _access, _audit, _user, _clock,
            Substitute.For<ILogger<TestDataSourceFormHandler>>(), policy: Policy);

    private DataSource? _stored;

    private void Stored()
    {
        var source = _stored = new DataSource(
            EcrCode.Create("PI_AIR"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Air" }),
            ExternalTransport.PiSqlClient, PiEndpoint, "DataSource.PI_AIR");
        typeof(Entity<int>).GetProperty("Id")!.SetValue(source, SourceId);
        _store.FindAsync(SourceId, Arg.Any<CancellationToken>()).Returns(source);
    }

    /// <summary>Драйвер на напіввідкритому сокеті: токен ігнорує, повертається лише коли відпустять.</summary>
    private sealed class HangingAdapter : IExternalDataSource
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public async Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false); // ⛔ навмисно без ct
            return [new SourceEntityDescriptor("E|A", "A", "E", null, null)];
        }

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
            => throw new NotSupportedException();
    }

    /// <summary>Драйвер, що блокує потік СИНХРОННО до першого await (як блокуючий Open() під OpenAsync).</summary>
    private sealed class BlockingAdapter : IExternalDataSource, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
        {
            Entered.TrySetResult();
            Release.Wait(CancellationToken.None); // ⛔ навмисно синхронно і без ct
            return Task.FromResult<IReadOnlyList<SourceEntityDescriptor>>([new SourceEntityDescriptor("E|A", "A", "E", null, null)]);
        }

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public void Dispose() => Release.Set();
    }

    /// <summary>Проба з форми, що блокує потік синхронно до першого await.</summary>
    private sealed class BlockingProbe : IExternalConnectionProbe, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();

        public ExternalTransport Transport => ExternalTransport.Sql;

        public Task ProbeAsync(DataSource spec, ResolvedCredentials? credentials, CancellationToken ct)
        {
            Entered.TrySetResult();
            Release.Wait(CancellationToken.None); // ⛔ навмисно синхронно і без ct
            return Task.CompletedTask;
        }

        public void Dispose() => Release.Set();
    }

    /// <summary>Джерело, що відповідає одразу.</summary>
    private sealed class AnsweringAdapter : IExternalDataSource
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
            {
            Interlocked.Increment(ref calls);
            return Task.FromResult<IReadOnlyList<SourceEntityDescriptor>>([new SourceEntityDescriptor("E|A", "A", "E", null, null)]);
        }

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
            => throw new NotSupportedException();
    }

    /// <summary>Проба з форми, що ігнорує токен і висить.</summary>
    private sealed class HangingProbe : IExternalConnectionProbe
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource EnteredTwice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ExternalTransport Transport { get; init; } = ExternalTransport.Sql;

        public async Task ProbeAsync(DataSource spec, ResolvedCredentials? credentials, CancellationToken ct)
        {
            (Interlocked.Increment(ref calls) == 1 ? Entered : EnteredTwice).TrySetResult();
            await Release.Task.ConfigureAwait(false); // ⛔ навмисно без ct
        }
    }
}
