using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Caching;

/// <summary>Tests that measure the memory of the whole process: what other tests keep meanwhile would be counted, so none runs beside them.</summary>
[CollectionDefinition("Memory of the process", DisableParallelization = true)]
public sealed class MemoryOfTheProcessGroup;

/// <summary>F354, F376: the memory that the places behind the number on the button of "My tasks" really take.</summary>
[Collection("Memory of the process")]
[Trait("Finding", "F376")]
public sealed class PermitTaskPlacesMemoryTests(ITestOutputHelper output)
{
    private static readonly DateOnly Day = new(2026, 1, 1);

    /// <summary>
    /// The limit counts what the search really takes, also when nearly every place is another one: the collection, the answer made of it and one as large that
    /// serves until then fit into it. Counted as the answer alone, they would take four times the limit.
    /// </summary>
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1_000)]
    public void The_limit_counts_what_the_search_really_takes(int kinds)
    {
        const long Limit = 50_000_000;
        var before = Held();
        var builder = new PermitTaskIndex.Builder();
        for (var permit = 1; permit <= 1_000; permit++)
        {
            builder.AddPermit(permit, 1, "P", Day);
        }

        for (var i = 0; builder.BytesAtMost < Limit; i++)
        {
            builder.AddPlace((i % 1_000) + 1, new PermitTaskPlaceKind(1, i % kinds, 202601, 5));
        }

        var (serving, next) = (builder.Build(), builder.Build());
        var taken = Held() - before;
        output.WriteLine($"{taken:N0} bytes taken, {builder.BytesAtMost:N0} counted");
        Assert.InRange(taken, Limit / 2, Limit * 11 / 10);
        Assert.True(next.Bytes * 2 < taken);
        GC.KeepAlive(serving);
        GC.KeepAlive(builder);
    }

    /// <summary>A thousand permits in a thousand documents each: a million places are kept as numbers.</summary>
    [Fact]
    public void A_million_places_take_four_million_bytes()
    {
        var builder = new PermitTaskIndex.Builder();
        for (var permit = 1; permit <= 1_000; permit++)
        {
            builder.AddPermit(permit, 1, $"P-{permit}", Day);
            for (var document = 1; document <= 1_000; document++)
            {
                builder.AddPlace(permit, new PermitTaskPlaceKind(document % 100, document, 202601, 5));
            }
        }

        var before = Held();
        var index = builder.Build();
        var held = Held() - before;
        output.WriteLine($"{held:N0} bytes held");
        using var cache = new PermitTaskPlacesCache(TimeProvider.System);
        cache.Replace("a", "7:1", new PermitTaskLook(index, [], []), DateTimeOffset.UtcNow);

        Assert.Equal(1_000, index.Kinds.Count);
        Assert.Equal(1_000_000, index.Permits.Sum(p => p.Places.Count));
        Assert.InRange(cache.BytesHeld, 4_000_000, 5_000_000);
        Assert.InRange(held, 0, 6_000_000);
        GC.KeepAlive(builder);
    }

    /// <summary>The memory in use, after what earlier tests left has been given back.</summary>
    private static long Held()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
