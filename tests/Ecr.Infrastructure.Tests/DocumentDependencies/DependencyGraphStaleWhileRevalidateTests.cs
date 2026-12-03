// tests/Ecr.Infrastructure.Tests/DocumentDependencies/DependencyGraphStaleWhileRevalidateTests.cs
using System.Collections.Concurrent;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Infrastructure.Tests.DocumentDependencies;

/// <summary>
/// ✎ b31 (graph-warm-refresh) на справжньому SQL: після спливу <see cref="DependencyGraphProvider.GraphLifetime"/> граф тієї
/// самої ревізії віддається одразу, перебудова — у фоні й одна; нова ревізія — як і доти синхронна збірка; збій фонової
/// перебудови не валить виклик і пробується знову.
/// </summary>
/// <remarks>
/// Спливання моделюється зняттям записів графа з кешу (стеля життя — абсолютна, часу в провайдера немає). Лічильник
/// перебудов — число читань <see cref="IMethodologyRegistryEdges.ListReadsAsync"/> (збірка читає його рівно раз).
/// Мутації (локально): прибрати гілку «старий граф» у <c>GetCoreAsync</c> → AC-1 червоний (виклик чекає й повертає НОВИЙ граф);
/// знімати <c>Refreshing</c> лише при успіху → AC-3 червоний; віддавати старий граф при зміні ревізії → AC-2 червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DependencyGraphStaleWhileRevalidateTests(SqlServerFixture sql)
{
    private sealed class CountingEdges(IMethodologyRegistryEdges inner) : IMethodologyRegistryEdges
    {
        public int Reads;
        public volatile bool Fail;
        public volatile TaskCompletionSource? Gate;

        public Task<string> RevisionAsync(CancellationToken ct) => inner.RevisionAsync(ct);

        public Task<IReadOnlyList<MethodologyRegistryReadRow>> ListReadsAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Fail ? throw new InvalidOperationException("збій тесту") : inner.ListReadsAsync(ct);
        }

        public Task<IReadOnlyList<MethodologyBindingRow>> ListBindingsAsync(CancellationToken ct) => inner.ListBindingsAsync(ct);

        public Task<IReadOnlyList<MethodologyResultReadRow>> ListResultReadsAsync(CancellationToken ct) => inner.ListResultReadsAsync(ct);
    }

    private sealed class ListLogger : ILogger<DependencyGraphProvider>
    {
        public readonly ConcurrentQueue<LogLevel> Levels = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Levels.Enqueue(logLevel);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required IMemoryCache Memory { get; init; }
        public required CountingEdges Edges { get; init; }
        public required ListLogger Log { get; init; }
        public required ServiceProvider Services { get; init; }
        public required IServiceScope Scope { get; init; }

        public IDependencyGraphProvider Provider => Scope.ServiceProvider.GetRequiredService<IDependencyGraphProvider>();

        public async ValueTask DisposeAsync()
        {
            Scope.Dispose();
            await Services.DisposeAsync();
        }
    }

    private Rig NewRig()
    {
        var memory = new MemoryCache(new MemoryCacheOptions());
        var log = new ListLogger();
        var services = new ServiceCollection();
        services.AddSingleton<IMemoryCache>(memory);
        services.AddScoped(_ => sql.CreateContext());
        var shared = new SharedEdges();
        services.AddScoped<IDependencyGraphProvider>(sp =>
        {
            var db = sp.GetRequiredService<EcrDbContext>();
            return new DependencyGraphProvider(
                db, memory, new RealFormulaEngine(), shared.Wrap(new MethodologyRegistryEdges(db)),
                new CacheLifetimes(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.Zero),
                scopes: sp.GetRequiredService<IServiceScopeFactory>(), log: log);
        });
        var root = services.BuildServiceProvider();
        return new Rig { Memory = memory, Edges = shared.Edges, Log = log, Services = root, Scope = root.CreateScope() };
    }

    /// <summary>Один лічильник на всі scope: головний провайдер і фоновий читають через той самий обгортник.</summary>
    private sealed class SharedEdges
    {
        private readonly CountingEdges _edges = new(null!);

        public CountingEdges Edges => _edges;

        public IMethodologyRegistryEdges Wrap(IMethodologyRegistryEdges inner) => new Forwarder(inner, _edges);

        private sealed class Forwarder(IMethodologyRegistryEdges inner, CountingEdges counter) : IMethodologyRegistryEdges
        {
            public Task<string> RevisionAsync(CancellationToken ct) => inner.RevisionAsync(ct);

            public async Task<IReadOnlyList<MethodologyRegistryReadRow>> ListReadsAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref counter.Reads);
                if (counter.Gate is { } gate)
                {
                    await gate.Task;
                }

                return counter.Fail ? throw new InvalidOperationException("збій тесту") : await inner.ListReadsAsync(ct);
            }

            public Task<IReadOnlyList<MethodologyBindingRow>> ListBindingsAsync(CancellationToken ct) => inner.ListBindingsAsync(ct);

            public Task<IReadOnlyList<MethodologyResultReadRow>> ListResultReadsAsync(CancellationToken ct) => inner.ListResultReadsAsync(ct);
        }
    }

    /// <summary>Спливання стелі життя: знімає записи графа (і його входів), ключ «останнього» залишає.</summary>
    private static void Expire(IMemoryCache memory)
    {
        var cache = (MemoryCache)memory;
        foreach (var key in cache.Keys.OfType<string>().ToList())
        {
            if (key.StartsWith("dependency-graph:", StringComparison.Ordinal) && key != "dependency-graph:rev"
                && !key.EndsWith("|last", StringComparison.Ordinal))
            {
                cache.Remove(key);
            }
        }
    }

    private static bool Rebuilt(IMemoryCache memory)
        => ((MemoryCache)memory).Keys.OfType<string>().Any(k => k.StartsWith("dependency-graph:tv", StringComparison.Ordinal)
                                                                && !k.EndsWith("|last", StringComparison.Ordinal));

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 600 && !done(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(done(), "умова не настала за 30 с");
    }

    [Fact]
    public async Task AC1_Після_спливу_стелі_виклики_дістають_чинний_граф_одразу_а_перебудова_одна_у_фоні()
    {
        await using var rig = NewRig();
        var first = await rig.Provider.GetAsync(CancellationToken.None);
        var readsBefore = rig.Edges.Reads;
        Assert.Equal(1, readsBefore);

        Expire(rig.Memory);

        // Фонова перебудова стоїть на «воротах»: поки вони зачинені, жоден виклик не може отримати новий граф.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Edges.Gate = gate;
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            // Запит — свій scope (свій DbContext), як на сервері.
            using var scope = rig.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IDependencyGraphProvider>().GetAsync(CancellationToken.None);
        })));

        Assert.All(results, g => Assert.Same(first, g));
        gate.SetResult();

        await WaitAsync(() => Rebuilt(rig.Memory));
        await WaitAsync(() => rig.Edges.Reads >= readsBefore + 1);
        await Task.Delay(500);
        Assert.Equal(readsBefore + 1, rig.Edges.Reads);

        var after = await rig.Provider.GetAsync(CancellationToken.None);
        Assert.NotSame(first, after);
        Assert.Equal(readsBefore + 1, rig.Edges.Reads);
    }

    [Fact]
    public async Task AC2_Зміна_ревізії_дає_нову_збірку_синхронно_а_не_старий_граф()
    {
        await using var rig = NewRig();
        var first = await rig.Provider.GetAsync(CancellationToken.None);
        var reads = rig.Edges.Reads;

        // Новий документ міняє ревізію (кількість/максимум документів) — ключ новий, «останнього» під ним немає.
        await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 209911);
        Expire(rig.Memory);

        var second = await rig.Provider.GetAsync(CancellationToken.None);

        Assert.NotSame(first, second);
        Assert.Equal(reads + 1, rig.Edges.Reads);
    }

    [Fact]
    public async Task AC3_Збій_фонової_перебудови_іде_в_журнал_виклик_не_падає_наступний_виклик_пробує_знову()
    {
        await using var rig = NewRig();
        var first = await rig.Provider.GetAsync(CancellationToken.None);
        var reads = rig.Edges.Reads;

        Expire(rig.Memory);
        rig.Edges.Fail = true;
        Assert.Same(first, await rig.Provider.GetAsync(CancellationToken.None));
        await WaitAsync(() => rig.Edges.Reads >= reads + 1 && rig.Log.Levels.Any(l => l == LogLevel.Warning));

        // Знову: той самий граф віддається, і перебудову пробують ще раз (запис «в польоті» не завис).
        for (var i = 0; i < 600 && rig.Edges.Reads < reads + 2; i++)
        {
            Assert.Same(first, await rig.Provider.GetAsync(CancellationToken.None));
            await Task.Delay(50);
        }

        Assert.True(rig.Edges.Reads >= reads + 2, "наступний виклик не пробує перебудову знову");

        rig.Edges.Fail = false;
        _ = await rig.Provider.GetAsync(CancellationToken.None);
        await WaitAsync(() => Rebuilt(rig.Memory));
        Assert.NotSame(first, await rig.Provider.GetAsync(CancellationToken.None));
    }
}
