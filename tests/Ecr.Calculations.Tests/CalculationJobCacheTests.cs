using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1): кеш задачі перерахунку (<see cref="CalculationJobCache"/>) — пакетні метадані (P1),
/// знімки довідників з одного джерела на задачу (P2-fix) і константи prepare на задачу (P4). Стелі звернень — тут на
/// підставних сховищах (детерміновано), на справжній базі — <c>ScriptMethodologyRunSqlTests.CommandCeilings</c>.
/// </summary>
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
}
