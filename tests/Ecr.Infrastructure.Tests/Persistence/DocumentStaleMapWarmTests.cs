using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// D-430 (LP-45): прогрів карти застарілості (<see cref="StaleMapWarmer"/>) і кеш відбитка довідників 60 с. Тести
/// рахують SQL-команди (інтерсептор), а не час; годинник рухається вручну.
/// </summary>
/// <remarks>
/// Мутації (detached-worktree): у <c>StaleMapWarmer.WarmOnceAsync</c> прибрати виклик <c>WarmAsync</c> - червоні
/// <c>Прогрів_...</c>; у <c>StaleResultsMapCache.RegistryFresh</c> прибрати перевірку віку (<c>LoadedAt</c>) -
/// червоний <c>Відбиток_довідників_...після_TTL</c>; прибрати перевірку <c>e.Epoch == epochNow</c> - червоні
/// <c>Відбиток_довідників_...епохи</c> і <c>...власна_правка_довідника</c>; прибрати
/// <c>StaleCountsEpoch.Find(db)?.Invalidate(db)</c> в <c>UnitOfWork</c> - червоний <c>...власна_правка_довідника</c>.
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const string RegistryFingerprintMarker = "CHECKSUM(Id, DataChangedAt)";

    /// <summary>Рахує запити карти й запити відбитка довідників; може провалювати запит відбитка.</summary>
    /// <param name="ownMonth">
    /// The month of the test. The shared database holds the months of other tests, some with many thousands of rows, and the warm-up asks for
    /// all of them. Their maps are asked for too and counted, but of a month without data: the tests look at which months are asked for,
    /// not at what is in the months of others.
    /// </param>
    private sealed class WarmProbe(int ownMonth) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private const int EmptyMonth = 190001;

        private readonly System.Collections.Concurrent.ConcurrentQueue<int> months = new();
        private int maps;
        private int deltas;
        private int authorMaps;
        private int registryFingerprints;
        private int failMap;
        private int failRegistry;

        /// <summary>Повні запити карти «*» (без вузьких запитів накладки й згрупованого запиту авторів).</summary>
        public int Maps => Volatile.Read(ref maps);

        /// <summary>The months of these maps, in the order they were asked for.</summary>
        public IReadOnlyList<int> Months => [.. months];

        /// <summary>Вузькі запити накладки «брудних документів» (<c>StaleMap:delta</c>).</summary>
        public int Deltas => Volatile.Read(ref deltas);

        /// <summary>Повні згруповані запити карт усіх авторів (<c>StaleMap:authors</c>).</summary>
        public int AuthorMaps => Volatile.Read(ref authorMaps);

        public int RegistryFingerprints => Volatile.Read(ref registryFingerprints);

        public CancellationTokenSource? StopOnFailure { get; set; }

        public void FailNextMapQuery() => Volatile.Write(ref failMap, 1);

        public void FailRegistryQueries(bool on) => Volatile.Write(ref failRegistry, on ? 1 : 0);

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(StaleResultsMapCache.DeltaTag, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref deltas);
            }
            else if (command.CommandText.Contains(StaleResultsMapCache.AuthorsTag, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref authorMaps);
            }
            else if (command.CommandText.Contains("MIN(t.At)", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref maps);

                var name = System.Text.RegularExpressions.Regex.Match(command.CommandText, @"\bPeriodKey = @(\w+)").Groups[1].Value;
                var month = command.Parameters.Cast<System.Data.Common.DbParameter>().Single(p => p.ParameterName.TrimStart('@') == name);
                months.Enqueue((int)month.Value!);
                if (!ownMonth.Equals(month.Value))
                {
                    month.Value = EmptyMonth;
                }

                if (Interlocked.Exchange(ref failMap, 0) == 1)
                {
                    StopOnFailure?.Cancel();
                    throw new InvalidOperationException("Warm probe: збій запиту карти");
                }
            }
            else if (command.CommandText.Contains(RegistryFingerprintMarker, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref registryFingerprints);
                if (Volatile.Read(ref failRegistry) == 1)
                {
                    throw new InvalidOperationException("Warm probe: збій відбитка довідників");
                }
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed record WarmRig(MapRig R, MovableClock Clock, WarmProbe Probe, ServiceProvider Provider, StaleMapWarmer Warmer);

    /// <summary>
    /// B86: період стенда прогріву - календарний місяць годинника прогріву (<c>Now + 2 год</c> = 202605). Його
    /// <see cref="StaleMapWarmer"/> бере завжди; «два найновіші періоди з актуальним прогоном» - зі СПІЛЬНОЇ бази, і
    /// чужий прогін новішого періоду (202602, 202603...) витісняв звідти 202601 - тест залежав від порядку класів.
    /// </summary>
    private static int WarmPeriod => (Now.AddHours(2).Year * 100) + Now.AddHours(2).Month;

    private async Task<WarmRig> WarmRigAsync()
    {
        var r = await RigAsync(WarmPeriod);
        var probe = new WarmProbe(r.Period);
        var clock = new MovableClock(Now.AddHours(2));
        var services = new ServiceCollection();
        services.AddDbContext<EcrDbContext>(o => o.UseSqlServer(sql.ConnectionString).AddInterceptors(probe));
        var provider = services.BuildServiceProvider();
        var warmer = new StaleMapWarmer(
            provider.GetRequiredService<IServiceScopeFactory>(), r.Cache, clock, r.Epoch, NullLogger<StaleMapWarmer>.Instance);
        return new WarmRig(r, clock, probe, provider, warmer);
    }

    private static DocumentStore WarmStore(WarmRig w, EcrDbContext db) => new(db, w.R.Cache, w.Clock, w.R.Epoch);

    private async Task<HashSet<long>> WarmPageAsync(WarmRig w)
    {
        await using var db = InterceptedContext(w.Probe, w.R.Epoch);
        return await StaleOnPageAsync(WarmStore(w, db), w.R);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогрів_завантажує_карту_рівно_раз_і_перелік_не_робить_синхронного_запиту_карти()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None);

        Assert.Contains(w.R.Period, warmed);
        Assert.Equal(warmed.Count, w.Probe.Maps);

        // Читач: ключ «*» уже в кеші, а епоха й відбиток збігаються - жодного запиту карти.
        Assert.Equal([w.R.A, w.R.B], (await WarmPageAsync(w)).Order());
        Assert.Equal(warmed.Count, w.Probe.Maps);

        // Другий прохід у межах TTL - лише попадання.
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        Assert.Equal(warmed.Count, w.Probe.Maps);
    }

    /// <summary>
    /// B86: спільна тестова база несе чужі актуальні прогони новіших періодів (DocumentYearStaleResultsStoreTests - 202602,
    /// перерахунки - 202603 тощо), і «два найновіші періоди з прогоном» їх і беруть. Період стенда прогріву закріплено
    /// за календарним місяцем годинника прогріву - його прогрівач бере завжди, незалежно від чужих прогонів.
    /// Доказ: два новіші актуальні прогони в arrange; з періодом стенда 202601 (як до B86) - червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогрів_гріє_період_стенда_навіть_коли_в_базі_є_новіші_актуальні_прогони()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        var seeded = await SeedCurrentPeriodsAsync(w, 202606, 2);
        try
        {
            var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None);

            Assert.Contains(w.R.Period, warmed);
            var maps = w.Probe.Maps;
            Assert.Equal([w.R.A, w.R.B], (await WarmPageAsync(w)).Order());
            Assert.Equal(maps, w.Probe.Maps);
        }
        finally
        {
            // Ретро 375 (F13 AU, P3): новіші Current-прогони цього тесту не лишаються в спільній базі - інакше вони
            // так само витісняли б період інших тестів «N найновіших» (саме той дефект, який лагодить B86).
            await SupersedeSeededAsync(w.R.Chain.ProjectId, seeded);
        }
    }

    private async Task SupersedeSeededAsync(int projectId, IReadOnlyList<int> periods)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE calc.CalculationRun SET Status = N'Superseded' "
            + "WHERE ProjectId = @project AND Status = N'Current' AND PeriodKey IN (SELECT value FROM OPENJSON(@periods))";
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@periods", "[" + string.Join(",", periods) + "]");
        _ = await command.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогрів_після_TTL_оновлює_карту_у_фоновому_проході_а_не_у_читача()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        await EditAsync(w.R.Fresh, w.R.Period, w.R.Chain.ColumnDefIds[1], Now.AddHours(1));
        w.R.Epoch.Bump(w.R.Period);
        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromSeconds(1));

        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        var before = w.Probe.Maps;
        Assert.True(before >= warmed.Count + 1);

        Assert.Equal(new[] { w.R.A, w.R.B, w.R.Fresh }.Order(), (await WarmPageAsync(w)).Order());
        Assert.Equal(before, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогрів_помилка_не_кешується_не_валить_прохід_і_наступний_прохід_довантажує()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        w.Probe.FailNextMapQuery();
        var first = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        var attempted = w.Probe.Maps;
        Assert.Equal(attempted - 1, first.Count);
        Assert.True(attempted >= 2);

        var second = await w.Warmer.WarmOnceAsync(CancellationToken.None);

        // Решта були попаданнями; довантажено лише період, що не вдався.
        Assert.Equal(attempted, second.Count);
        Assert.Equal(attempted + 1, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогрів_не_дає_чужому_ключу_автора_прогрітий_запис_доступ_не_порушується()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        var mapsAfterWarm = w.Probe.Maps;

        // Проєкт поза доступом читача: порожньо навіть при прогрітій карті.
        await using (var db = InterceptedContext(w.Probe, w.R.Epoch))
        {
            var hidden = await StaleOnPageAsync(WarmStore(w, db), w.R, [w.R.Chain.ProjectId + 1_000_000]);
            Assert.Empty(hidden);
        }

        // Фільтр автора - власний запис «автори» (D-432): прогрітий «*» його не обслуговує - один згрупований запит,
        // а не повний запит «*» (Maps не росте); результат - лише B.
        await using var db2 = InterceptedContext(w.Probe, w.R.Epoch);
        var byUser = await WarmStore(w, db2).ListAsync(
            projectId: null, new PeriodKeyFilter(w.R.Period),
            new DocumentListFilter(null, null, ResultsStale: true, StaleByUserId: 62),
            new CursorRequest(Limit: 200), [w.R.Chain.ProjectId], CancellationToken.None);
        Assert.Equal([w.R.B], byUser.Items.Select(d => d.Id));
        Assert.Equal(mapsAfterWarm, w.Probe.Maps);
        Assert.Equal(1, w.Probe.AuthorMaps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відбиток_довідників_кешується_60_с_один_запит_на_N_читань_і_свіжий_після_TTL()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        for (var i = 0; i < 4; i++)
        {
            _ = await WarmPageAsync(w);
        }

        Assert.Equal(1, w.Probe.RegistryFingerprints);

        w.Clock.Advance(StaleResultsMapCache.RegistryFingerprintTtl - TimeSpan.FromSeconds(1));
        _ = await WarmPageAsync(w);
        Assert.Equal(1, w.Probe.RegistryFingerprints);

        w.Clock.Advance(TimeSpan.FromSeconds(2));
        _ = await WarmPageAsync(w);
        Assert.Equal(2, w.Probe.RegistryFingerprints);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відбиток_довідників_після_підйому_епохи_читається_свіжий()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        _ = await WarmPageAsync(w);
        _ = await WarmPageAsync(w);
        Assert.Equal(1, w.Probe.RegistryFingerprints);

        // Правка комірок періоду довідників не стосується: кеш відбитка не скидається.
        w.R.Epoch.Bump(w.R.Period);
        _ = await WarmPageAsync(w);
        Assert.Equal(1, w.Probe.RegistryFingerprints);

        // Глобальний підйом (довідник, невідомий період) - скидає.
        w.R.Epoch.Bump();
        _ = await WarmPageAsync(w);
        Assert.Equal(2, w.Probe.RegistryFingerprints);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відбиток_довідників_власна_правка_довідника_скидає_кеш_одразу_без_TTL()
    {
        var (registryId, r) = await RegistryRigAsync(Now.AddHours(-1), withEdge: true);
        var probe = new WarmProbe(r.Period);
        var clock = new MovableClock(Now.AddHours(2));
        using var _ = r.Cache;

        await using (var read = InterceptedContext(probe, r.Epoch))
        {
            Assert.False(await FlagAsync(new DocumentStore(read, r.Cache, clock, r.Epoch), r, r.Fresh));
        }

        Assert.Equal(1, probe.RegistryFingerprints);

        // Власний запис значень довідника: ревізія даних росте, UnitOfWork ставить мітку і піднімає епоху.
        await using (var write = InterceptedContext(probe, r.Epoch))
        {
            var registry = await write.RegistryDefs.SingleAsync(d => d.Id == registryId);
            registry.BumpDataRevision();
            await new UnitOfWork(write, new TestClock(Now.AddHours(1))).SaveChangesAsync(CancellationToken.None);
        }

        await using var after = InterceptedContext(probe, r.Epoch);
        Assert.True(await FlagAsync(new DocumentStore(after, r.Cache, clock, r.Epoch), r, r.Fresh));
        Assert.Equal(2, probe.RegistryFingerprints);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відбиток_довідників_збій_читання_віддає_старе_до_2_TTL_а_далі_помилка()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        _ = await WarmPageAsync(w);
        w.Probe.FailRegistryQueries(true);
        w.Clock.Advance(StaleResultsMapCache.RegistryFingerprintTtl + TimeSpan.FromSeconds(1));

        // Старий запис (< 2xTTL) рятує читача; збій не кешується як успіх.
        _ = await WarmPageAsync(w);
        Assert.True(w.Probe.RegistryFingerprints >= 2, "збій мав бути спробою читання, а не мовчки пропущеним");

        w.Clock.Advance(StaleResultsMapCache.RegistryFingerprintTtl);
        await Assert.ThrowsAnyAsync<Exception>(() => WarmPageAsync(w));

        w.Probe.FailRegistryQueries(false);
        _ = await WarmPageAsync(w);
    }

    // ---- LP-45, lane D: кільце (усі Current-періоди), власне вікно SWR запису кільця, HotPeriodLimit ----
    // Мутації: у StaleResultsMapCache прибрати `Window` з Entry/вікно з TryStale (повернути const 120 с) - червоний
    // `Кільце_запис_живе_у_вікні_SWR_15_хв...`; у StaleMapWarmer.HotPeriodsAsync `Take(ring ? 120 : hotLimit)` -> `Take(hotLimit)` -
    // червоний `Кільце_прогріває_усі_Current_періоди...`; `Take(hotLimit)` -> `Take(2)` - червоний `HotPeriodLimit_...`.

    /// <summary>Фабрика областей фонового оновлення, що падає одразу: фоновий reload у тесті вікна не ходить у БД.</summary>
    private sealed class FailingScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("фонове оновлення вимкнено в тесті");
    }

    private static async Task<IReadOnlyList<int>> SeedCurrentPeriodsAsync(WarmRig w, int first, int count)
    {
        await using var db = w.R.Builder.CreateContext();
        var periods = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var run = new Ecr.Domain.Entities.Calculations.CalculationRun(
                w.R.Chain.ProjectId, first + i, triggeredByUserId: null, Now, null);
            run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            periods.Add(first + i);
        }

        await db.SaveChangesAsync(CancellationToken.None);
        return periods;
    }

    /// <summary>Очікуваний набір: календарні (годинник 2026-05) + періоди з Current-прогоном (всі або N найновіших).</summary>
    private async Task<HashSet<int>> ExpectedWarmAsync(bool ring, int hotLimit)
    {
        var current = new List<int>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT PeriodKey FROM calc.CalculationRun WHERE Status = N'Current' AND PeriodKey IS NOT NULL";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            current.Add(reader.GetInt32(0));
        }

        var set = new HashSet<int> { 202605, 202604 };
        set.UnionWith(ring ? current : current.OrderByDescending(p => p).Take(hotLimit));
        return set;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кільце_прогріває_усі_Current_періоди_по_одному_разу_і_оновлює_їх_після_TTL()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var all = await ExpectedWarmAsync(ring: true, hotLimit: 2);
        var hot = await ExpectedWarmAsync(ring: false, hotLimit: 2);
        Assert.True(all.Count > hot.Count + 5, "дані мають розрізняти кільце й гарячі");

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: true);

        Assert.Equal(all.Order(), warmed.Order());
        Assert.Equal(all.Order(), w.Probe.Months.Order());

        // Другий прохід у межах TTL - лише попадання; після TTL - кожен ключ оновлено рівно раз.
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: true);
        Assert.Equal(all.Count, w.Probe.Maps);
        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromSeconds(1));
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: true);
        Assert.Equal(all.Count * 2, w.Probe.Maps);
    }

    /// <summary>
    /// AN-155f: кільце чергує повні завантаження з паузою (не довше стелі) - після кожного періоду, крім останнього;
    /// гарячий прохід пауз не робить. Мутація: прибрати очікування в <c>WarmOnceAsync</c> - червоний (0 пауз).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кільце_робить_паузу_між_періодами_не_довшу_за_стелю_а_гарячий_прохід_ні()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var all = await ExpectedWarmAsync(ring: true, hotLimit: 2);

        var pauses = new List<TimeSpan>();
        var cap = TimeSpan.FromMilliseconds(3);
        var warmer = new StaleMapWarmer(
            w.Provider.GetRequiredService<IServiceScopeFactory>(), w.R.Cache, w.Clock, w.R.Epoch, NullLogger<StaleMapWarmer>.Instance)
        {
            RingPauseCap = cap,
            Delay = (pause, _) =>
            {
                pauses.Add(pause);
                return Task.CompletedTask;
            },
        };

        _ = await warmer.WarmOnceAsync(CancellationToken.None, ring: false);
        Assert.Empty(pauses);

        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromSeconds(1));
        var warmed = await warmer.WarmOnceAsync(CancellationToken.None, ring: true);
        Assert.Equal(all.Count, warmed.Count);
        Assert.Equal(all.Count - 1, pauses.Count);
        Assert.All(pauses, pause => Assert.InRange(pause, TimeSpan.Zero, cap));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кільце_запис_живе_у_вікні_SWR_15_хв_а_запис_гарячого_проходу_через_150_с_ні()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        var scopes = new FailingScopes();

        async Task<IReadOnlyDictionary<long, DateTime?>?> ReadAsync()
        {
            await using var db = InterceptedContext(w.Probe, w.R.Epoch);
            var maps = await new StaleResultsMapCache(db, w.R.Cache, w.Clock, w.R.Epoch, scopeFactory: scopes)
                .GetAsync(w.R.Period, [null], CancellationToken.None);
            return maps[0];
        }

        // Кільце: запис за 150 с (> TTL + 120 с) ще віддається як SWR - ТОЙ САМИЙ екземпляр карти, не нове завантаження.
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: true);
        var ringMap = await ReadAsync();
        Assert.NotNull(ringMap);
        w.Clock.Advance(TimeSpan.FromSeconds(150));
        Assert.Same(ringMap, await ReadAsync());

        // Гарячий прохід (вікно 120 с): через 150 с запис уже поза вікном - синхронне перезавантаження (інший екземпляр).
        var w2 = await WarmRigAsync();
        using var cacheLease2 = w2.R.Cache;
        await using var providerLease2 = w2.Provider;
        _ = await w2.Warmer.WarmOnceAsync(CancellationToken.None);
        var scopes2 = new FailingScopes();
        await using var db0 = InterceptedContext(w2.Probe, w2.R.Epoch);
        var hotMap = (await new StaleResultsMapCache(db0, w2.R.Cache, w2.Clock, w2.R.Epoch, scopeFactory: scopes2)
            .GetAsync(w2.R.Period, [null], CancellationToken.None))[0];
        w2.Clock.Advance(TimeSpan.FromSeconds(150));
        await using var db1 = InterceptedContext(w2.Probe, w2.R.Epoch);
        var after = (await new StaleResultsMapCache(db1, w2.R.Cache, w2.Clock, w2.R.Epoch, scopeFactory: scopes2)
            .GetAsync(w2.R.Period, [null], CancellationToken.None))[0];
        Assert.NotSame(hotMap, after);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task HotPeriodLimit_береться_з_параметра_а_не_константи_два()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var expected = await ExpectedWarmAsync(ring: false, hotLimit: 5);

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: false, hotLimit: 5);

        Assert.Equal(expected.Order(), warmed.Order());
        Assert.Equal(expected.Count, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кільце_помилка_одного_періоду_не_зупиняє_решту_і_йде_послідовно()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var all = await ExpectedWarmAsync(ring: true, hotLimit: 2);

        w.Probe.FailNextMapQuery();
        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: true);

        Assert.Equal(all.Count - 1, warmed.Count);
        Assert.Equal(all.Count, w.Probe.Maps);
    }

    /// <summary>Запам'ятовує <c>CommandTimeout</c> повного запиту карти прогріву.</summary>
    private sealed class MapTimeoutProbe : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int seconds = -1;

        public int MapQueryTimeout => Volatile.Read(ref seconds);

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("MIN(t.At)", StringComparison.Ordinal)
                && !command.CommandText.Contains(StaleResultsMapCache.DeltaTag, StringComparison.Ordinal)
                && !command.CommandText.Contains(StaleResultsMapCache.AuthorsTag, StringComparison.Ordinal))
            {
                Volatile.Write(ref seconds, command.CommandTimeout);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// P3: повний запит карти прогріву йде під стелею перерахунку (180 с), а не під глобальними 60 с.
    /// Мутація: прибрати <c>IRecalcCommandTimeout.Apply()</c> у <c>StaleMapWarmer.WarmOnceAsync</c> - таймаут 60, тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогрів_виконує_запит_карти_під_стелею_таймауту_перерахунку()
    {
        var r = await RigAsync(WarmPeriod);
        using var cacheLease = r.Cache;
        var probe = new MapTimeoutProbe();
        var services = new ServiceCollection();
        services.AddDbContext<EcrDbContext>(o => o.UseSqlServer(sql.ConnectionString, s => s.CommandTimeout(60)).AddInterceptors(probe));
        services.AddSingleton(Ecr.Infrastructure.Jobs.RecalcCommandTimeoutPolicy.From(180));
        services.AddScoped<IRecalcCommandTimeout, Ecr.Infrastructure.Jobs.RecalcCommandTimeout>();
        await using var provider = services.BuildServiceProvider();
        var warmer = new StaleMapWarmer(
            provider.GetRequiredService<IServiceScopeFactory>(), r.Cache, new MovableClock(Now.AddHours(2)), r.Epoch,
            NullLogger<StaleMapWarmer>.Instance);

        var warmed = await warmer.WarmOnceAsync(CancellationToken.None);

        Assert.Contains(r.Period, warmed);
        Assert.Equal(180, probe.MapQueryTimeout);
        Assert.True(Ecr.Infrastructure.Jobs.RecalcCommandTimeoutPolicy.Default >= 180);
        Assert.Equal(30, Ecr.Infrastructure.Jobs.RecalcCommandTimeoutPolicy.From(1).Seconds);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Прогрів_завантажує_карту_рівно_раз_і_перелік_не_робить_синхронного_запиту_карти()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None);

        Assert.Contains(w.R.Period, warmed);
        Assert.Equal(warmed.Count, w.Probe.Maps);

        // Читач: ключ «*» уже в кеші, а епоха й відбиток збігаються - жодного запиту карти.
        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromMinutes(10));
        Assert.Equal([w.R.A, w.R.B], (await WarmPageAsync(w)).Order());
        Assert.Equal(warmed.Count, w.Probe.Maps);

        // Другий прохід у межах TTL - лише попадання.
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        Assert.Equal(warmed.Count, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Прогрів_гріє_період_стенда_навіть_коли_в_базі_є_новіші_актуальні_прогони()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        var seeded = await SeedCurrentPeriodsAsync(w, 202606, 2);
        try
        {
            var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None);

            Assert.Contains(w.R.Period, warmed);
            var maps = w.Probe.Maps;
            w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromMinutes(10));
        Assert.Equal([w.R.A, w.R.B], (await WarmPageAsync(w)).Order());
            Assert.Equal(maps, w.Probe.Maps);
        }
        finally
        {
            // Ретро 375 (F13 AU, P3): новіші Current-прогони цього тесту не лишаються в спільній базі - інакше вони
            // так само витісняли б період інших тестів «N найновіших» (саме той дефект, який лагодить B86).
            await SupersedeSeededAsync(w.R.Chain.ProjectId, seeded);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Прогрів_після_TTL_оновлює_карту_у_фоновому_проході_а_не_у_читача()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        await EditAsync(w.R.Fresh, w.R.Period, w.R.Chain.ColumnDefIds[1], Now.AddHours(1));
        w.R.Epoch.Bump(w.R.Period);
        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromSeconds(1));

        var before = w.Probe.Maps;
        Assert.True(before >= warmed.Count + 1);

        Assert.Equal(new[] { w.R.A, w.R.B, w.R.Fresh }.Order(), (await WarmPageAsync(w)).Order());
        Assert.Equal(before, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Прогрів_помилка_не_кешується_не_валить_прохід_і_наступний_прохід_довантажує()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        w.Probe.FailNextMapQuery();
        var first = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        var attempted = w.Probe.Maps;
        Assert.Equal(attempted - 1, first.Count);
        Assert.True(attempted >= 2);

        var second = first;

        // Решта були попаданнями; довантажено лише період, що не вдався.
        Assert.Equal(attempted, second.Count);
        Assert.Equal(attempted + 1, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Прогрів_не_дає_чужому_ключу_автора_прогрітий_запис_доступ_не_порушується()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;

        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None);
        var mapsAfterWarm = w.Probe.Maps;

        // Проєкт поза доступом читача: порожньо навіть при прогрітій карті.
        await using (var db = InterceptedContext(w.Probe, w.R.Epoch))
        {
            var hidden = await StaleOnPageAsync(WarmStore(w, db), w.R, [w.R.Chain.ProjectId + 1_000_000]);
            Assert.Empty(hidden);
        }

        // Фільтр автора - власний запис «автори» (D-432): прогрітий «*» його не обслуговує - один згрупований запит,
        // а не повний запит «*» (Maps не росте); результат - лише B.
        await using var db2 = InterceptedContext(w.Probe, w.R.Epoch);
        var byUser = await WarmStore(w, db2).ListAsync(
            projectId: null, new PeriodKeyFilter(w.R.Period),
            new DocumentListFilter(null, null, ResultsStale: true, StaleByUserId: null),
            new CursorRequest(Limit: 200), [w.R.Chain.ProjectId], CancellationToken.None);
        Assert.Equal([w.R.B], byUser.Items.Select(d => d.Id));
        Assert.Equal(mapsAfterWarm, w.Probe.Maps);
        Assert.Equal(1, w.Probe.AuthorMaps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Кільце_прогріває_усі_Current_періоди_по_одному_разу_і_оновлює_їх_після_TTL()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var all = await ExpectedWarmAsync(ring: true, hotLimit: 2);
        var hot = await ExpectedWarmAsync(ring: false, hotLimit: 2);
        Assert.True(all.Count > hot.Count + 5, "дані мають розрізняти кільце й гарячі");

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: false);

        Assert.Equal(all.Order(), warmed.Order());
        Assert.Equal(all.Order(), w.Probe.Months.Order());

        // Другий прохід у межах TTL - лише попадання; після TTL - кожен ключ оновлено рівно раз.
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: false);
        Assert.Equal(all.Count, w.Probe.Maps);
        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromSeconds(1));
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: false);
        Assert.Equal(all.Count * 2, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Кільце_робить_паузу_між_періодами_не_довшу_за_стелю_а_гарячий_прохід_ні()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var all = await ExpectedWarmAsync(ring: true, hotLimit: 2);

        var pauses = new List<TimeSpan>();
        var cap = TimeSpan.FromMilliseconds(3);
        var warmer = new StaleMapWarmer(
            w.Provider.GetRequiredService<IServiceScopeFactory>(), w.R.Cache, w.Clock, w.R.Epoch, NullLogger<StaleMapWarmer>.Instance)
        {
            RingPauseCap = cap,
            Delay = (pause, _) =>
            {
                Assert.True(pause >= TimeSpan.Zero);
                return Task.CompletedTask;
            },
        };

        _ = await warmer.WarmOnceAsync(CancellationToken.None, ring: false);
        Assert.Empty(pauses);

        w.Clock.Advance(StaleResultsMapCache.Ttl + TimeSpan.FromSeconds(1));
        var warmed = await warmer.WarmOnceAsync(CancellationToken.None, ring: true);
        Assert.Equal(all.Count, warmed.Count);
        Assert.Equal(all.Count - 1, pauses.Count);
        Assert.All(pauses, pause => Assert.InRange(pause, TimeSpan.Zero, cap));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Кільце_запис_живе_у_вікні_SWR_15_хв_а_запис_гарячого_проходу_через_150_с_ні()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        var scopes = new FailingScopes();

        async Task<IReadOnlyDictionary<long, DateTime?>?> ReadAsync()
        {
            await using var db = InterceptedContext(w.Probe, w.R.Epoch);
            var maps = await new StaleResultsMapCache(db, w.R.Cache, w.Clock, w.R.Epoch, scopeFactory: scopes)
                .GetAsync(w.R.Period, [null], CancellationToken.None);
            return maps[0];
        }

        // Кільце: запис за 150 с (> TTL + 120 с) ще віддається як SWR - ТОЙ САМИЙ екземпляр карти, не нове завантаження.
        _ = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: false);
        var ringMap = await ReadAsync();
        Assert.NotNull(ringMap);
        w.Clock.Advance(TimeSpan.FromSeconds(150));
        Assert.Same(ringMap, await ReadAsync());

        // Гарячий прохід (вікно 120 с): через 150 с запис уже поза вікном - синхронне перезавантаження (інший екземпляр).
        var w2 = await WarmRigAsync();
        using var cacheLease2 = w2.R.Cache;
        await using var providerLease2 = w2.Provider;
        _ = await w2.Warmer.WarmOnceAsync(CancellationToken.None);
        var scopes2 = new FailingScopes();
        await using var db0 = InterceptedContext(w2.Probe, w2.R.Epoch);
        var hotMap = (await new StaleResultsMapCache(db0, w2.R.Cache, w2.Clock, w2.R.Epoch, scopeFactory: scopes2)
            .GetAsync(w2.R.Period, [null], CancellationToken.None))[0];
        w2.Clock.Advance(TimeSpan.FromSeconds(150));
        await using var db1 = InterceptedContext(w2.Probe, w2.R.Epoch);
        var after = (await new StaleResultsMapCache(db1, w2.R.Cache, w2.Clock, w2.R.Epoch, scopeFactory: scopes2)
            .GetAsync(w2.R.Period, [null], CancellationToken.None))[0];
        Assert.NotSame(hotMap, after);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_HotPeriodLimit_береться_з_параметра_а_не_константи_два()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var expected = await ExpectedWarmAsync(ring: false, hotLimit: 5);

        var warmed = await w.Warmer.WarmOnceAsync(CancellationToken.None, ring: false, hotLimit: 2);

        Assert.Equal(expected.Order(), warmed.Order());
        Assert.Equal(expected.Count, w.Probe.Maps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task FAULT_Кільце_помилка_одного_періоду_не_зупиняє_решту_і_йде_послідовно()
    {
        var w = await WarmRigAsync();
        using var cacheLease = w.R.Cache;
        await using var providerLease = w.Provider;
        _ = await SeedCurrentPeriodsAsync(w, 202501, 10);
        var all = await ExpectedWarmAsync(ring: true, hotLimit: 2);

        using var stop = new CancellationTokenSource();
        w.Probe.StopOnFailure = stop;
        w.Probe.FailNextMapQuery();
        var warmed = await w.Warmer.WarmOnceAsync(stop.Token, ring: true);

        Assert.Equal(all.Count - 1, warmed.Count);
        Assert.Equal(all.Count, w.Probe.Maps);
    }
}
