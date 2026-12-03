// tests/Ecr.Application.Tests/Calculations/BoundedCacheTests.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// b30 AC-2: кеші, що живуть увесь процес (розбір формул, факти скриптів, згадки формул), мають суворі межі розміру.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>BoundedCache.Set</c> прибрати скидання при повному кеші - усі три тести червоні.
/// </remarks>
public sealed class BoundedCacheTests
{
    [Fact]
    public void Кеш_не_перевищує_межі_і_скидається_цілком_при_переповненні()
    {
        var cache = new BoundedCache<int, string>(3);
        for (var i = 0; i < 3; i++)
        {
            cache.Set(i, "v" + i);
        }

        Assert.Equal(3, cache.Count);
        cache.Set(1, "again");
        Assert.Equal(3, cache.Count);
        Assert.Equal(0, cache.Evictions);

        cache.Set(99, "new");
        Assert.Equal(1, cache.Count);
        Assert.Equal(1, cache.Evictions);
        Assert.True(cache.TryGetValue(99, out var v));
        Assert.Equal("new", v);
        Assert.False(cache.TryGetValue(0, out _));
    }

    [Fact]
    public void Паралельні_вставки_не_обганяють_межу()
    {
        const int Max = 50;
        var cache = new BoundedCache<int, int>(Max);
        var over = 0;
        Parallel.For(0, 20_000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            cache.Set(i, i);
            if (cache.Count > Max)
            {
                Interlocked.Increment(ref over);
            }
        });

        Assert.Equal(0, over);
        Assert.InRange(cache.Count, 1, Max);
    }

    [Fact]
    public void Факти_скриптів_тримаються_в_межі_MaxFacts()
    {
        for (var i = 0; i < ScriptRegistryScopeReader.MaxFacts + 40; i++)
        {
            ScriptRegistryScopeReader.Read($"b30 bound {Guid.NewGuid():N} {i}", NumericMode.Strict, isLibrary: false, isModuleLevel: false);
        }

        Assert.InRange(ScriptRegistryScopeReader.KnownCount, 1, ScriptRegistryScopeReader.MaxFacts);
    }
}
