using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Caching;

/// <summary>The memory the resolved entry lists of registries may take.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "integ-silent-read-limits")]
public sealed class RegistryEntryCacheTests
{
    private const int LargeRegistry = 22_725;

    private static readonly IReadOnlyList<RegistryEntry> Large = List(LargeRegistry);

    [Fact]
    public async Task A_thousand_revisions_of_a_large_registry_keep_one_list()
    {
        var cache = new RegistryEntryCache(TimeProvider.System);

        for (var revision = 1; revision <= 1_000; revision++)
        {
            await cache.GetOrAddAsync(Key(revision, "2026-01-31"), _ => Task.FromResult(Large), default);
            Assert.True(cache.RowsHeld <= RegistryEntryCache.MaxRows, $"revision {revision}: {cache.RowsHeld} rows held");
        }

        // Of the earlier revisions nothing is left, not only what the ceiling did not allow.
        Assert.Equal(LargeRegistry, cache.RowsHeld);
    }

    [Fact]
    public async Task Dates_of_one_revision_stay_below_the_ceiling_and_the_last_asked_for_is_kept()
    {
        var cache = new RegistryEntryCache(TimeProvider.System);
        var builds = 0;

        Task<IReadOnlyList<RegistryEntry>> Build(CancellationToken ct)
        {
            builds++;
            return Task.FromResult(Large);
        }

        await cache.GetOrAddAsync(Key(1, "kept"), Build, default);
        for (var day = 0; day < 365; day++)
        {
            await cache.GetOrAddAsync(Key(1, day.ToString(CultureInfo.InvariantCulture)), Build, default);
            await cache.GetOrAddAsync(Key(1, "kept"), Build, default);
            Assert.True(cache.RowsHeld <= RegistryEntryCache.MaxRows, $"day {day}: {cache.RowsHeld} rows held");
        }

        Assert.Equal(366, builds);
    }

    [Fact]
    public async Task A_late_list_of_an_earlier_revision_does_not_replace_the_new_one()
    {
        var cache = new RegistryEntryCache(TimeProvider.System);
        var earlier = List(3);
        var later = List(4);

        await cache.GetOrAddAsync(Key(2, "d"), _ => Task.FromResult(later), default);
        Assert.Same(earlier, await cache.GetOrAddAsync(Key(1, "d"), _ => Task.FromResult(earlier), default));

        Assert.Equal(4, cache.RowsHeld);
        Assert.Same(later, await cache.GetOrAddAsync(Key(2, "d"), _ => throw new InvalidOperationException("read again"), default));
    }

    [Fact]
    public async Task Another_registry_is_not_dropped_and_an_oversized_list_is_given_but_not_kept()
    {
        var cache = new RegistryEntryCache(TimeProvider.System, maxRows: 10);
        await cache.GetOrAddAsync(new RegistryEntryListKey("A", 1, "d"), _ => Task.FromResult(List(4)), default);
        await cache.GetOrAddAsync(new RegistryEntryListKey("B", 7, "d"), _ => Task.FromResult(List(5)), default);
        Assert.Equal(9, cache.RowsHeld);

        Assert.Equal(11, (await cache.GetOrAddAsync(new RegistryEntryListKey("C", 1, "d"), _ => Task.FromResult(List(11)), default)).Count);
        Assert.Equal(9, cache.RowsHeld);
    }

    private static RegistryEntryListKey Key(long revision, string slice) => new("LARGE", revision, slice);

    private static IReadOnlyList<RegistryEntry> List(int count)
        => [.. Enumerable.Range(1, count).Select(i => RegistryEntry.ForSnapshot(
            i, 1, EcrCode.Create(string.Create(CultureInfo.InvariantCulture, $"E{i}")),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "entry" }), i))];
}
