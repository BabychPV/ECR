using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Caching;

/// <summary>F352: the places behind the number on the button of "My tasks" are searched for once, one search at a time, and not kept for long.</summary>
[Trait("Finding", "F352")]
public sealed class PermitTaskPlacesCacheTests
{
    [Fact]
    public async Task A_hundred_who_ask_the_same_wait_for_one_search()
    {
        using var cache = new PermitTaskPlacesCache(new Clock());
        var gate = new TaskCompletionSource();
        var searches = 0;
        async Task<PermitTaskPlaces> SearchAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref searches);
            await gate.Task;
            return Places(3);
        }

        var asked = Enumerable.Range(0, 100).Select(_ => cache.GetOrAddAsync("a", "first", SearchAsync, CancellationToken.None)).ToList();
        gate.SetResult();
        await Task.WhenAll(asked);
        await cache.GetOrAddAsync("a", "first", SearchAsync, CancellationToken.None);

        Assert.Equal(1, searches);
        Assert.Equal(3, cache.PlacesHeld);
    }

    [Fact]
    public async Task Different_questions_are_searched_for_one_after_another()
    {
        using var cache = new PermitTaskPlacesCache(new Clock());
        var (now, most) = (0, 0);
        async Task<PermitTaskPlaces> SearchAsync(CancellationToken ct)
        {
            most = Math.Max(most, Interlocked.Increment(ref now));
            await Task.Yield();
            Interlocked.Decrement(ref now);
            return Places(1);
        }

        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => cache.GetOrAddAsync($"q{i}", "first", SearchAsync, CancellationToken.None))));

        Assert.Equal(1, most);
        Assert.Equal(50, cache.PlacesHeld);
    }

    [Fact]
    public async Task An_answer_is_given_up_after_five_minutes_and_a_failed_search_is_not_kept()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.GetOrAddAsync("a", "first", _ => throw new InvalidOperationException("no database"), CancellationToken.None));
        var first = await AskAsync(cache, "a", 1);

        clock.Now += PermitTaskPlacesCache.Lifetime - TimeSpan.FromSeconds(1);
        Assert.Same(first, await AskAsync(cache, "a", 1));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.NotSame(first, await AskAsync(cache, "a", 1));
        Assert.Equal(1, cache.PlacesHeld);
    }

    [Fact]
    public async Task The_oldest_answers_go_when_there_are_too_many_places_and_a_huge_one_is_not_kept()
    {
        using var cache = new PermitTaskPlacesCache(new Clock(), maxPlaces: 10);
        var first = await AskAsync(cache, "a", 4);
        var second = await AskAsync(cache, "b", 4);
        await AskAsync(cache, "huge", 11);
        Assert.Equal(8, cache.PlacesHeld);

        await AskAsync(cache, "c", 4);
        Assert.Equal(8, cache.PlacesHeld);
        Assert.Same(second, await AskAsync(cache, "b", 4));
        Assert.NotSame(first, await AskAsync(cache, "a", 4));
    }

    /// <summary>What somebody has just found takes the place of all steps of the question; a search that began before it does not come back over it.</summary>
    [Fact]
    public async Task A_new_look_replaces_what_is_kept_and_an_older_search_does_not_replace_it()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        await AskAsync(cache, "a", 1);
        await cache.GetOrAddAsync("a", "rest", _ => Task.FromResult(Places(2)), CancellationToken.None);
        var other = await AskAsync(cache, "b", 3);
        var gate = new TaskCompletionSource<PermitTaskPlaces>();
        var older = cache.GetOrAddAsync("a", "slow", _ => gate.Task, CancellationToken.None);

        clock.Now += TimeSpan.FromSeconds(1);
        var looked = Places(5);
        cache.Replace("a", "first", looked, clock.Now);
        gate.SetResult(Places(7));
        await older;

        Assert.Same(looked, await AskAsync(cache, "a", 1));
        Assert.Same(other, await AskAsync(cache, "b", 1));
        Assert.Equal(8, cache.PlacesHeld);
    }

    /// <summary>The key names every project of a person and every permit asked for: an answer without places takes that memory too.</summary>
    [Theory]
    [InlineData("the projects")]
    [InlineData("the permits of a later look")]
    [InlineData("the order of the permits")]
    public async Task Empty_answers_with_long_lists_do_not_get_past_the_limit(string what)
    {
        using var cache = new PermitTaskPlacesCache(new Clock(), maxPlaces: 1_000);
        var many = string.Join(',', Enumerable.Range(10_000, 1_000));
        var found = new PermitTaskPlaces([], [], what == "the order of the permits" ? [.. Enumerable.Range(1, 1_500).Select(i => (long)i)] : []);
        for (var i = 0; i < 50; i++)
        {
            await cache.GetOrAddAsync(
                what == "the projects" ? $"q{i}|{many}" : $"q{i}",
                what == "the permits of a later look" ? $"rest:{many}" : "first",
                _ => Task.FromResult(found),
                CancellationToken.None);
        }

        // Each takes some 12,000 bytes, as much as 120 places: eight of them fit.
        Assert.InRange(cache.PlacesHeld, 900, 1_000);
    }

    private static Task<PermitTaskPlaces> AskAsync(PermitTaskPlacesCache cache, string key, int places)
        => cache.GetOrAddAsync(key, "first", _ => Task.FromResult(Places(places)), CancellationToken.None);

    private static PermitTaskPlaces Places(int count)
        => new([.. Enumerable.Range(1, count).Select(i => new PermitTaskPlace(i, 1, $"P{i}", new DateOnly(2026, 1, 1), 1, i, null, null))], [], []);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
