using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Caching;

/// <summary>
/// F352, F354: the places behind the number on the button of "My tasks" are searched for once, one search at a time, and not kept for long. Few sets of
/// projects are looked at one by one; more of them share one search.
/// </summary>
[Trait("Finding", "F354")]
public sealed class PermitTaskPlacesCacheTests
{
    private const string State = "7:1";
    private static readonly DateOnly Day = new(2026, 1, 1);

    [Fact]
    public async Task A_hundred_who_ask_the_same_wait_for_one_look()
    {
        using var cache = new PermitTaskPlacesCache(new Clock());
        var gate = new TaskCompletionSource();
        var looks = 0;
        async Task<PermitTaskLook> LookAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref looks);
            await gate.Task;
            return Look(3);
        }

        var asked = Enumerable.Range(0, 100).Select(_ => cache.GetOwnAsync("a", State, LookAsync, CancellationToken.None)).ToList();
        gate.SetResult();
        await Task.WhenAll(asked);
        await cache.GetOwnAsync("a", State, LookAsync, CancellationToken.None);

        Assert.Equal(1, looks);
    }

    /// <summary>A thousand people with a thousand different sets of projects at the same moment: a look for each would be a thousand searches.</summary>
    [Fact]
    public async Task A_thousand_different_sets_are_answered_by_a_few_looks_and_one_search_and_never_two_at_a_time()
    {
        using var cache = new PermitTaskPlacesCache(new Clock());
        var (now, most, looks, searches) = (0, 0, 0, 0);
        async Task<T> WorkAsync<T>(T found)
        {
            InterlockedMax(ref most, Interlocked.Increment(ref now));
            await Task.Delay(2);
            Interlocked.Decrement(ref now);
            return found;
        }

        async Task AskOneAsync(int i)
        {
            var own = await cache.GetOwnAsync($"q{i}", State, _ => { Interlocked.Increment(ref looks); return WorkAsync(Look(1)); }, CancellationToken.None);
            if (own is null)
            {
                Assert.Single((await cache.GetSharedAsync(Day, State, _ => { Interlocked.Increment(ref searches); return WorkAsync(Index(1)); }, CancellationToken.None)).Permits);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 1_000).Select(i => Task.Run(() => AskOneAsync(i))));

        Assert.Equal(1, searches);
        Assert.InRange(looks, 0, PermitTaskPlacesCache.SetsForShared - 1);
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Few_sets_are_looked_at_by_themselves_and_again_when_the_others_have_gone()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        for (var i = 1; i < PermitTaskPlacesCache.SetsForShared; i++)
        {
            Assert.NotNull(await OwnAsync(cache, $"q{i}"));
        }

        // The same people again are no more of them.
        clock.Now += PermitTaskPlacesCache.Lifetime - TimeSpan.FromSeconds(1);
        Assert.NotNull(await OwnAsync(cache, "q1"));
        Assert.Null(await OwnAsync(cache, "one more"));

        clock.Now += PermitTaskPlacesCache.Lifetime;
        Assert.NotNull(await OwnAsync(cache, "one more"));
    }

    [Fact]
    public async Task What_everybody_shares_is_taken_before_a_new_look()
    {
        using var cache = new PermitTaskPlacesCache(new Clock());
        var shared = await SharedAsync(cache);

        Assert.Null(await OwnAsync(cache, "a"));
        Assert.Same(shared, await SharedAsync(cache));
        Assert.NotSame(shared, await cache.GetSharedAsync(Day.AddDays(1), State, _ => Task.FromResult(Index(1)), CancellationToken.None));
    }

    [Fact]
    public async Task An_answer_is_given_up_after_five_minutes_and_a_failure_of_the_moment_is_not_kept()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.GetOwnAsync("a", State, _ => throw new InvalidOperationException("no database"), CancellationToken.None));
        var first = await OwnAsync(cache, "a");
        var shared = await SharedAsync(cache);

        clock.Now += PermitTaskPlacesCache.Lifetime - TimeSpan.FromSeconds(1);
        Assert.Same(first, await OwnAsync(cache, "a"));
        Assert.Same(shared, await SharedAsync(cache));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.NotSame(shared, await SharedAsync(cache));
        cache.Forget(await SharedAsync(cache));
        Assert.NotSame(first, await OwnAsync(cache, "a"));
    }

    /// <summary>Somebody has saved a permit: one more minute, counted from the first who asks with the new state, not from each.</summary>
    [Fact]
    public async Task After_a_change_of_a_permit_what_is_kept_serves_one_more_minute()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        var own = await OwnAsync(cache, "a");
        var shared = await SharedAsync(cache);

        Assert.Same(own, await OwnAsync(cache, "a", state: "7:2"));
        Assert.Same(shared, await SharedAsync(cache, "7:2"));
        clock.Now += PermitTaskPlacesCache.Grace - TimeSpan.FromSeconds(1);
        Assert.Same(own, await OwnAsync(cache, "a", state: "7:3"));
        Assert.Same(shared, await SharedAsync(cache, "7:3"));

        clock.Now += TimeSpan.FromSeconds(1);
        var newer = await SharedAsync(cache, "7:3");
        Assert.NotSame(shared, newer);
        Assert.Null(await OwnAsync(cache, "a", state: "7:3"));
        clock.Now += PermitTaskPlacesCache.Grace;
        Assert.Same(newer, await SharedAsync(cache, "7:3"));
    }

    /// <summary>A search of 48 seconds while permits are saved all the time: one every five minutes, and no number is older than that.</summary>
    [Fact]
    public async Task A_long_search_is_repeated_every_five_minutes_and_not_with_every_change()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        var searches = 0;
        Task<PermitTaskIndex> LongAsync(string state) => cache.GetSharedAsync(
            Day,
            state,
            _ =>
            {
                searches++;
                clock.Now += TimeSpan.FromSeconds(48);
                return Task.FromResult(Index(1));
            },
            CancellationToken.None);

        await LongAsync("0");
        for (var minute = 1; minute <= 4; minute++)
        {
            clock.Now += TimeSpan.FromSeconds(59);
            await LongAsync($"{minute}");
        }

        Assert.Equal(1, searches);
        clock.Now += TimeSpan.FromSeconds(16);
        await LongAsync("5");
        Assert.Equal(2, searches);
    }

    /// <summary>The database gave up after a minute: whoever asks hears that, and the database is not asked again at once.</summary>
    [Fact]
    public async Task A_search_that_failed_after_a_long_time_is_not_tried_again_for_five_minutes()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        var searches = 0;
        Task<PermitTaskIndex> FailAsync() => cache.GetSharedAsync(
            Day,
            State,
            _ =>
            {
                searches++;
                clock.Now += TimeSpan.FromSeconds(60);
                throw new TimeoutException("too long");
            },
            CancellationToken.None);

        for (var i = 0; i < 10; i++)
        {
            await Assert.ThrowsAsync<TimeoutException>(FailAsync);
        }

        Assert.Equal(1, searches);
        await Assert.ThrowsAsync<TimeoutException>(() => OwnAsync(cache, "a"));
        clock.Now += PermitTaskPlacesCache.Lifetime;
        Assert.NotNull(await SharedAsync(cache));
    }

    [Fact]
    public async Task The_oldest_looks_go_when_there_is_no_room_and_a_huge_one_is_not_kept()
    {
        var one = await SizeAsync(4);
        using var cache = new PermitTaskPlacesCache(new Clock(), maxBytes: (one * 2) + 10);
        var first = await OwnAsync(cache, "a", 4);
        var second = await OwnAsync(cache, "b", 4);
        await OwnAsync(cache, "c", 400);
        Assert.Equal(one * 2, cache.BytesHeld);

        await OwnAsync(cache, "d", 4);
        Assert.Equal(one * 2, cache.BytesHeld);
        Assert.Same(second, await OwnAsync(cache, "b", 4));
        Assert.NotSame(first, await OwnAsync(cache, "a", 4));
    }

    /// <summary>The shared places are kept however many they are, or everybody would search for them again; the looks make room.</summary>
    [Fact]
    public async Task The_shared_places_stay_and_the_looks_make_room_for_them()
    {
        using var cache = new PermitTaskPlacesCache(new Clock(), maxBytes: await SizeAsync(4));
        await OwnAsync(cache, "a", 4);
        var shared = await cache.GetSharedAsync(Day, State, _ => Task.FromResult(Index(100)), CancellationToken.None);

        Assert.Same(shared, await SharedAsync(cache));
        cache.Forget(shared);
        Assert.Equal(0, cache.BytesHeld);
    }

    /// <summary>A thousand permits in a thousand documents each: a million places are kept as numbers.</summary>
    [Fact]
    public async Task A_million_places_take_four_million_bytes()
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

        var before = GC.GetTotalMemory(forceFullCollection: true);
        var index = builder.Build();
        var held = GC.GetTotalMemory(forceFullCollection: true) - before;
        using var cache = new PermitTaskPlacesCache(new Clock());
        await cache.GetSharedAsync(Day, State, _ => Task.FromResult(index), CancellationToken.None);

        Assert.Equal(1_000, index.Kinds.Count);
        Assert.Equal(1_000_000, index.Permits.Sum(p => p.Places.Count));
        Assert.InRange(cache.BytesHeld, 4_000_000, 5_000_000);
        Assert.InRange(held, 0, 6_000_000);
        GC.KeepAlive(builder);
    }

    /// <summary>What somebody has just read exactly takes the place of the look; one that began before it does not come back over it.</summary>
    [Fact]
    public async Task The_exact_list_replaces_what_is_kept_and_an_older_look_does_not_replace_it()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock);
        var other = await OwnAsync(cache, "b", 3);
        var gate = new TaskCompletionSource<PermitTaskLook>();
        var older = cache.GetOwnAsync("a", State, _ => gate.Task, CancellationToken.None);

        clock.Now += TimeSpan.FromSeconds(1);
        var looked = Look(5);
        cache.Replace("a", State, looked, clock.Now);
        gate.SetResult(Look(7));
        await older;
        await SharedAsync(cache);

        Assert.Same(looked, await OwnAsync(cache, "a"));
        Assert.Same(other, await OwnAsync(cache, "b"));
    }

    /// <summary>The key names every project of a person: an answer without places takes that memory too.</summary>
    [Theory]
    [InlineData("the projects")]
    [InlineData("the order of the permits")]
    public void Empty_answers_with_long_lists_do_not_get_past_the_limit(string what)
    {
        using var cache = new PermitTaskPlacesCache(new Clock(), maxBytes: 100_000);
        var many = string.Join(',', Enumerable.Range(10_000, 1_000));
        var found = new PermitTaskLook(Index(0), [], what == "the order of the permits" ? [.. Enumerable.Range(1, 1_500).Select(i => (long)i)] : []);
        for (var i = 0; i < 50; i++)
        {
            cache.Replace(what == "the projects" ? $"q{i}|{many}" : $"q{i}", State, found, DateTimeOffset.UnixEpoch.AddYears(56));
        }

        // Each takes some 12,000 bytes: eight of them fit.
        Assert.InRange(cache.BytesHeld, 85_000, 100_000);
    }

    private static async Task<long> SizeAsync(int permits)
    {
        using var cache = new PermitTaskPlacesCache(new Clock());
        await OwnAsync(cache, "a", permits);
        return cache.BytesHeld;
    }

    private static Task<PermitTaskLook?> OwnAsync(PermitTaskPlacesCache cache, string question, int permits = 1, string state = State)
        => cache.GetOwnAsync(question, state, _ => Task.FromResult(Look(permits)), CancellationToken.None);

    private static Task<PermitTaskIndex> SharedAsync(PermitTaskPlacesCache cache, string state = State)
        => cache.GetSharedAsync(Day, state, _ => Task.FromResult(Index(1)), CancellationToken.None);

    private static PermitTaskLook Look(int permits) => new(Index(permits), [], []);

    private static PermitTaskIndex Index(int permits)
        => PermitTaskIndex.Of(Enumerable.Range(1, permits).Select(i => new PermitTaskPlace(i, 1, "P", Day, 1, i, null, null)));

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
