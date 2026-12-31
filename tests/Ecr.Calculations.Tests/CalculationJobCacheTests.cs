using Ecr.Application.Ports;
using Ecr.Calculations.Tests.Scripting;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1): кеш задачі перерахунку (<see cref="CalculationJobCache"/>) — пакетні метадані (P1),
/// знімки довідників з одного джерела на задачу (P2-fix) і константи prepare на задачу (P4). Стелі звернень — тут на
/// підставних сховищах (детерміновано), на справжній базі — <c>ScriptMethodologyRunSqlTests.CommandCeilings</c>.
/// </summary>
/// <remarks>
/// ⛔ Мутаційні докази (локально, не в коміті): прибрати делегування в кеш задачі з
/// <c>RegistrySnapshotCache.GetOrLoadAsync</c> — червоніє <see cref="Знімки_двох_прогонів_і_двох_дат_задачі_одне_читання_джерела"/>;
/// прибрати <c>JobCachedAsync</c> з програми в <c>ScriptCalculationModule</c> —
/// <see cref="Prepare_у_задачі_читає_скрипт_і_склад_версії_раз_на_задачу"/>.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class CalculationJobCacheTests
{
    [Fact]
    public async Task Пакет_lookup_довідників_один_на_оголошені_методології_і_не_оголошена_дочитується_одним_запитом()
    {
        using var scope = CalculationJobCache.Begin();
        var cache = scope.Cache;
        cache.Announce([1, 2, 3]);
        var calls = new List<int[]>();
        Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> Load(IReadOnlyCollection<int> ids, CancellationToken ct)
        {
            calls.Add([.. ids]);
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(
                ids.Where(id => id != 2).ToDictionary(id => id, id => (IReadOnlyList<int>)[id * 10]));
        }

        var results = await Task.WhenAll(
            Enumerable.Range(0, 12).Select(i => cache.LookupRegistryIdsAsync((i % 3) + 1, Load, default)));
        Assert.Equal([1, 2, 3], Assert.Single(calls));
        Assert.Equal([10], results[0]);
        Assert.Empty(results[1]);
        Assert.Equal([30], results[2]);

        // Неоголошена методологія — ще одне читання, лише її.
        Assert.Equal([40], await cache.LookupRegistryIdsAsync(4, Load, default));
        Assert.Equal(2, calls.Count);
        Assert.Equal([4], calls[1]);
        Assert.Equal(2, cache.LookupBatchCount);
    }

    [Fact]
    public async Task Невдале_пакетне_читання_не_кешується()
    {
        using var scope = CalculationJobCache.Begin();
        var attempts = 0;
        Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>> Load(IReadOnlyCollection<int> ids, CancellationToken ct)
        {
            if (++attempts == 1)
            {
                throw new InvalidOperationException("transient");
            }

            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>>(
                new Dictionary<int, IReadOnlyDictionary<string, byte?>>
                {
                    [7] = new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase) { ["Y"] = 2 },
                });
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Cache.OutputScalesAsync(7, Load, default));
        var scales = await scope.Cache.OutputScalesAsync(7, Load, default);
        Assert.Equal((byte)2, scales["y"]);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Область_задачі_вкладена_і_повертає_попередню()
    {
        Assert.Null(CalculationJobCache.Current);
        using (var outer = CalculationJobCache.Begin())
        {
            Assert.Same(outer.Cache, CalculationJobCache.Current);
            using (var inner = CalculationJobCache.Begin())
            {
                Assert.Same(inner.Cache, CalculationJobCache.Current);
            }

            Assert.Same(outer.Cache, CalculationJobCache.Current);

            // Тече в паралельні гілки (Parallel.ForEachAsync оркестратора).
            var seen = new System.Collections.Concurrent.ConcurrentBag<CalculationJobCache?>();
            await Parallel.ForEachAsync(Enumerable.Range(0, 4), async (_, _) =>
            {
                await Task.Yield();
                seen.Add(CalculationJobCache.Current);
            });
            Assert.All(seen, c => Assert.Same(outer.Cache, c));
        }

        Assert.Null(CalculationJobCache.Current);
    }

    [Fact]
    public async Task Знімки_двох_прогонів_і_двох_дат_задачі_одне_читання_джерела()
    {
        var asOf = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var loader = Loader(out var source);

        using (CalculationJobCache.Begin())
        {
            // Два прогони (періоди) задачі — два кеші прогону з однаковим моментом.
            var run1 = new RegistrySnapshotCache(asOf);
            var run2 = new RegistrySnapshotCache(asOf);
            await run1.GetOrLoadAsync([3, 1], new DateOnly(2026, 10, 31), loader, default);
            await run2.GetOrLoadAsync([1, 3], new DateOnly(2026, 11, 30), loader, default);
            await run2.GetOrLoadAsync([1, 3], new DateOnly(2026, 11, 30), loader, default);
            await run2.GetOrLoadSourceAsync([1, 3], loader, default);
        }

        await loader.Received(1).LoadSourceAsync(Arg.Any<IReadOnlyCollection<int>>(), asOf, Arg.Any<CancellationToken>());
        await loader.DidNotReceive().LoadAsync(
            Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateOnly>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());

        // ≡ LoadAsync(ids, date, asOf): знімок на дату будується з джерела в пам'яті.
        source.Received(1).Build(new DateOnly(2026, 10, 31));
        source.Received(1).Build(new DateOnly(2026, 11, 30));
    }

    /// <summary>
    /// I19: the calculator keeps an entry for each run of a job until the job ends. It holds the snapshots of the job and none of its own, so letting it go
    /// after the month would free nothing but the entry.
    /// </summary>
    [Fact]
    [Trait("Finding", "I19")]
    public async Task Twelve_runs_of_a_job_hold_the_snapshots_the_job_holds_anyway()
    {
        var asOf = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var loader = Loader(out _);
        using var scope = CalculationJobCache.Begin();
        var ofJob = new List<IRegistrySnapshot>();
        for (var month = 1; month <= 12; month++)
        {
            ofJob.Add(await scope.Cache.GetOrLoadSnapshotAsync([1, 3], new DateOnly(2026, month, 28), asOf, loader, default));
        }

        var runs = new RegistrySnapshotCache[12];
        for (var month = 1; month <= 12; month++)
        {
            runs[month - 1] = new RegistrySnapshotCache(asOf);
            Assert.Same(ofJob[month - 1], await runs[month - 1].GetOrLoadAsync([1, 3], new DateOnly(2026, month, 28), loader, default));
        }

        Assert.All(runs, r => Assert.Equal(1, r.Count));
        await loader.Received(1).LoadSourceAsync(Arg.Any<IReadOnlyCollection<int>>(), asOf, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Поза_задачею_знімок_як_до_кроку_на_кожен_прогін()
    {
        var asOf = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var loader = Loader(out _);

        await new RegistrySnapshotCache(asOf).GetOrLoadAsync([1], new DateOnly(2026, 10, 31), loader, default);
        await new RegistrySnapshotCache(asOf).GetOrLoadAsync([1], new DateOnly(2026, 10, 31), loader, default);

        await loader.Received(2).LoadAsync(
            Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateOnly>(), asOf, Arg.Any<CancellationToken>());
        await loader.DidNotReceive().LoadSourceAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Різні_моменти_не_змішуються_в_кеші_задачі()
    {
        var loader = Loader(out _);
        using (CalculationJobCache.Begin())
        {
            await new RegistrySnapshotCache(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .GetOrLoadAsync([1], new DateOnly(2026, 1, 31), loader, default);
            await new RegistrySnapshotCache(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                .GetOrLoadAsync([1], new DateOnly(2026, 1, 31), loader, default);
        }

        await loader.Received(2).LoadSourceAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Перелік_довідників_методології_раз_на_задачу_а_не_на_прогін()
    {
        var resolved = 0;
        Task<IReadOnlyList<int>> Resolve()
        {
            resolved++;
            return Task.FromResult<IReadOnlyList<int>>([5]);
        }

        using (CalculationJobCache.Begin())
        {
            await new RegistrySnapshotCache(null).GetOrResolveRegistryIdsAsync("17|script|GAS", Resolve);
            await new RegistrySnapshotCache(null).GetOrResolveRegistryIdsAsync("17|script|GAS", Resolve);
        }

        Assert.Equal(1, resolved);

        await new RegistrySnapshotCache(null).GetOrResolveRegistryIdsAsync("17|script|GAS", Resolve);
        await new RegistrySnapshotCache(null).GetOrResolveRegistryIdsAsync("17|script|GAS", Resolve);
        Assert.Equal(3, resolved);
    }

    [Fact]
    public async Task Prepare_у_задачі_читає_скрипт_і_склад_версії_раз_на_задачу()
    {
        var stand = new ScriptStand("rows from T1;\noutput Y: kg = row.V * 2;");
        stand.AddTable("T1").Column("V").Row("R1", ("V", 3m));
        var module = stand.Module;
        var period = new PeriodKey(ScriptStand.PeriodValue);

        using (CalculationJobCache.Begin())
        {
            // Два прогони задачі (як два періоди) і граф залежностей (ReadsBindingsAsync) — одна програма, один склад.
            await module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, new RegistrySnapshotCache(null), default);
            await module.ReadsBindingsAsync(stand.Methodology, stand.Main.InstanceId, new DateOnly(2099, 1, 31), default);
            await module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, new RegistrySnapshotCache(null), default);
        }

        await stand.Store.Received(1).GetScriptAsync(ScriptStand.VersionId, Arg.Any<CancellationToken>());
        await stand.Store.Received(1).GetOutputsAsync(ScriptStand.VersionId, Arg.Any<CancellationToken>());
        await stand.Store.Received(1).GetSubstancesAsync(ScriptStand.VersionId, Arg.Any<CancellationToken>());
        await stand.Store.Received(1).ResolveImportsAsync(ScriptStand.VersionId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());

        // Поза задачею — як до кроку: на кожен виклик.
        stand.Store.ClearReceivedCalls();
        await module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, new RegistrySnapshotCache(null), default);
        await module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, new RegistrySnapshotCache(null), default);
        await stand.Store.Received(2).GetScriptAsync(ScriptStand.VersionId, Arg.Any<CancellationToken>());

        // Число те саме.
        var (output, _) = await stand.RunAsync();
        Assert.Equal(6m, ScriptStand.Value(output, "Y"));
    }

    [Fact]
    public async Task Пакетні_entry_дають_те_саме_що_поодинокі_без_урахування_регістру()
    {
        var store = Substitute.For<IRegistryStore>();
        var gas = new Ecr.Domain.Entities.Configuration.RegistryDef(
            EcrCode.Create("GAS"), new LocalizedText(new Dictionary<string, string> { ["en"] = "gas" }), false);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(gas, 11);
        store.FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<Ecr.Domain.Entities.Configuration.RegistryDef>)[gas]);
        var h2s = new Ecr.Domain.Entities.Dictionaries.RegistryEntry(
            11, EcrCode.Create("H2S"), new LocalizedText(new Dictionary<string, string> { ["en"] = "h2s" }));
        typeof(Ecr.Domain.Abstractions.Entity<long>).GetProperty("Id")!.SetValue(h2s, 501L);
        store.FindEntriesByCodesAsync(11, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<Ecr.Domain.Entities.Dictionaries.RegistryEntry>)[h2s]);

        var found = await ScriptCalculationModule.EntriesBatchAsync(
            store, [("gas", "h2s"), ("GAS", "CO2"), ("NOPE", "X")], default);

        Assert.Equal(501L, Assert.Single(found).Value);
        Assert.Equal("GAS\u0001H2S", Assert.Single(found).Key);
        await store.Received(1).FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
        await store.Received(1).FindEntriesByCodesAsync(11, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// perf-registry-definition-repeat-reads, the ceiling: the methodologies of a job name the same few registries, each its own set of
    /// them. A registry is looked up by its code once per job, not once per methodology. A code nobody has is asked by each: the registry may be added.
    /// </summary>
    /// <param name="methodologies">Methodologies of the job.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task A_registry_is_looked_up_by_its_code_once_per_job_however_many_methodologies_name_it(int methodologies)
    {
        var store = Substitute.For<IRegistryStore>();
        var gas = new Ecr.Domain.Entities.Configuration.RegistryDef(
            EcrCode.Create("GAS"), new LocalizedText(new Dictionary<string, string> { ["en"] = "gas" }), false);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(gas, 11);
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        store.FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (var code in (IReadOnlyCollection<string>)ci[0])
                {
                    asked.Enqueue(code.ToUpperInvariant());
                }

                return (IReadOnlyList<Ecr.Domain.Entities.Configuration.RegistryDef>)[gas];
            });
        store.FindEntriesByCodesAsync(11, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<Ecr.Domain.Entities.Dictionaries.RegistryEntry>)[.. ((IReadOnlyCollection<string>)ci[1]).Select(c =>
                new Ecr.Domain.Entities.Dictionaries.RegistryEntry(
                    11, EcrCode.Create(c), new LocalizedText(new Dictionary<string, string> { ["en"] = c })))]);

        for (var job = 1; job <= 2; job++)
        {
            asked.Clear();
            using (CalculationJobCache.Begin())
            {
                await Parallel.ForEachAsync(Enumerable.Range(1, methodologies), async (n, ct) =>
                {
                    // The first names one registry, the others also one that does not exist; the letter case differs.
                    (string, string)[] refs = n == 1 ? [("GAS", "E1")] : [("gas", $"E{n}"), ("NOPE", "X")];
                    Assert.Single(await ScriptCalculationModule.EntriesBatchAsync(store, refs, ct));
                });
            }

            // The second job asks again: a registry changed in between must be seen.
            Assert.Equal(["GAS", .. Enumerable.Repeat("NOPE", methodologies - 1)], asked.Order(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// perf-registry-definition-repeat-reads: two registries of one job keep their own ids, also when one is asked for after the other;
    /// only the code that is not known yet is read.
    /// </summary>
    [Fact]
    public async Task Two_registries_of_a_job_keep_their_own_ids_and_only_the_unknown_code_is_read()
    {
        static Ecr.Domain.Entities.Configuration.RegistryDef Registry(string code, int id)
        {
            var registry = new Ecr.Domain.Entities.Configuration.RegistryDef(
                EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), false);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(registry, id);
            return registry;
        }

        List<Ecr.Domain.Entities.Configuration.RegistryDef> all = [Registry("GAS", 11), Registry("UNIT", 12)];
        var asked = new List<string>();
        Task<IReadOnlyList<Ecr.Domain.Entities.Configuration.RegistryDef>> LoadAsync(IReadOnlyCollection<string> codes, CancellationToken ct)
        {
            asked.Add(string.Join(',', codes));
            return Task.FromResult<IReadOnlyList<Ecr.Domain.Entities.Configuration.RegistryDef>>(
                [.. all.Where(d => codes.Contains(d.Code, StringComparer.OrdinalIgnoreCase))]);
        }

        using var scope = CalculationJobCache.Begin();
        var job = CalculationJobCache.Current!;

        var first = await job.RegistryIdsAsync(["GAS"], LoadAsync, default);
        var both = await job.RegistryIdsAsync(["unit", "gas"], LoadAsync, default);

        Assert.Equal(11, Assert.Single(first).Value);
        Assert.Equal(2, both.Count);
        Assert.Equal(11, both["GAS"]);
        Assert.Equal(12, both["UNIT"]);
        Assert.Equal(["GAS", "unit"], asked);

        // A code without a registry is not remembered as such: once added, the registry is found.
        Assert.Empty(await job.RegistryIdsAsync(["NEW"], LoadAsync, default));
        all.Add(Registry("NEW", 13));
        Assert.Equal(13, Assert.Single(await job.RegistryIdsAsync(["NEW"], LoadAsync, default)).Value);
        await job.RegistryIdsAsync(["NEW"], LoadAsync, default);
        Assert.Equal(["GAS", "unit", "NEW", "NEW"], asked);
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1284 LOW, SourceDocumentCompositionReader.PerJobAsync): спільне завантаження почала гілка A своїм токеном;
    /// A скасовано — гілка B (свій токен живий) не падає слідом, а дочитує значення своїм завантажувачем.
    /// </summary>
    [Fact]
    public async Task Скасована_гілка_не_валить_іншу_що_чекає_того_самого_ключа()
    {
        using var scope = CalculationJobCache.Begin();
        var cache = scope.Cache;
        using var a = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = cache.GetOrAddAsync(
            "template",
            async () =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, a.Token).ConfigureAwait(false);
                return "з гілки A";
            },
            a.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = cache.GetOrAddAsync("template", () => Task.FromResult("з гілки B"), CancellationToken.None);

        await a.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal("з гілки B", await second.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>F429: units, scales and shared reads live as long as the setup they were read under; an unknown setup trusts nothing.</summary>
    [Fact]
    public async Task Another_setup_forgets_the_units_the_scales_and_the_shared_reads()
    {
        using var scope = CalculationJobCache.Begin();
        var cache = scope.Cache;
        var reads = 0;

        Assert.False(await cache.ForgetOtherSetupAsync("a", default));
        Assert.Equal((1, (byte)1, 1), await ReadAsync());
        Assert.False(await cache.ForgetOtherSetupAsync("a", default));
        Assert.Equal((1, (byte)1, 1), await ReadAsync());
        Assert.True(await cache.ForgetOtherSetupAsync("b", default));
        Assert.Equal((2, (byte)2, 2), await ReadAsync());
        Assert.True(await cache.ForgetOtherSetupAsync(null, default));
        Assert.True(await cache.ForgetOtherSetupAsync(null, default));
        Assert.Equal((3, (byte)3, 3), await ReadAsync());

        async Task<(int Unit, byte? Scale, int Shared)> ReadAsync()
        {
            var next = reads + 1;
            var units = await cache.OutputColumnUnitsAsync(
                1, (_, _) => Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<OutputColumnUnit>>>(
                    new Dictionary<int, IReadOnlyList<OutputColumnUnit>> { [1] = [new OutputColumnUnit("Y", 1, next)] }), default);
            var scales = await cache.OutputScalesAsync(
                1, (_, _) => Task.FromResult<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>>(
                    new Dictionary<int, IReadOnlyDictionary<string, byte?>> { [1] = new Dictionary<string, byte?> { ["Y"] = (byte)next } }), default);
            var shared = await CalculationJobCache.SharedReadAsync("versions", () => Task.FromResult(next), default);
            reads = shared;
            return (units[0].UnitId, scales["Y"], shared);
        }
    }

    private static IRegistrySnapshotLoader Loader(out IRegistrySnapshotSource source)
    {
        var built = Substitute.For<IRegistrySnapshotSource>();
        built.Build(Arg.Any<DateOnly>()).Returns(_ => Substitute.For<IRegistrySnapshot>());
        var loader = Substitute.For<IRegistrySnapshotLoader>();
        loader.LoadSourceAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(built);
        loader.LoadAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateOnly>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Substitute.For<IRegistrySnapshot>());
        source = built;
        return loader;
    }
}
