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

    /// <summary>Only the tests of the patience are impatient: on a loaded machine the others would be told that the number is not known yet.</summary>
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task A_hundred_who_ask_the_same_wait_for_one_look()
    {
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = Long };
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
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = Long };
        var (now, most, looks, searches) = (0, 0, 0, 0);
        async Task<T> WorkAsync<T>(T found)
        {
            InterlockedMax(ref most, Interlocked.Increment(ref now));
            await Task.Delay(2);
            Interlocked.Decrement(ref now);
            return found;
        }

        var search = new Search(1) { Before = async _ => { Interlocked.Increment(ref searches); await WorkAsync(true); } };
        async Task AskOneAsync(int i)
        {
            var own = await cache.GetOwnAsync($"q{i}", State, _ => { Interlocked.Increment(ref looks); return WorkAsync(Look(1)); }, CancellationToken.None);
            if (own is null)
            {
                Assert.Single((await SharedAsync(cache, search: search))!.Permits);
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
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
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
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = Long };
        var shared = await SharedAsync(cache);

        Assert.Null(await OwnAsync(cache, "a"));
        Assert.Same(shared, await SharedAsync(cache));
        Assert.NotSame(shared, await SharedAsync(cache, day: Day.AddDays(1)));
    }

    [Fact]
    public async Task An_answer_is_given_up_after_five_minutes_and_a_failure_of_the_moment_is_not_kept()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.GetOwnAsync("a", State, _ => throw new InvalidOperationException("no database"), CancellationToken.None));
        var first = await OwnAsync(cache, "a");
        var shared = await SharedAsync(cache);

        clock.Now += PermitTaskPlacesCache.Lifetime - TimeSpan.FromSeconds(1);
        Assert.Same(first, await OwnAsync(cache, "a"));
        Assert.Same(shared, await SharedAsync(cache));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.NotSame(shared, await SharedAsync(cache));
        clock.Now += PermitTaskPlacesCache.Lifetime;
        Assert.NotSame(first, await OwnAsync(cache, "a"));
    }

    /// <summary>A document that stood for others is gone: who noticed it gets a newer answer, the others keep theirs until it is there.</summary>
    [Fact]
    public async Task An_outdated_answer_is_searched_for_again_and_serves_the_others_until_then()
    {
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = Long };
        var old = await SharedAsync(cache);
        var gate = new TaskCompletionSource();
        var newer = SharedAsync(cache, search: new Search(1) { Before = _ => gate.Task }, outdated: old);

        Assert.Same(old, await SharedAsync(cache));
        gate.SetResult();
        Assert.NotSame(old, await newer);
        Assert.Same(await newer, await SharedAsync(cache));
    }

    /// <summary>Somebody has saved a permit: one more minute, counted from the first who asks with the new state, not from each.</summary>
    [Fact]
    public async Task After_a_change_of_a_permit_what_is_kept_serves_one_more_minute()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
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

    /// <summary>
    /// A search of 48 seconds while permits are saved all the time: not one with every change, and the next begins before the old answer ends, so that nobody
    /// waits and no number is older than five minutes.
    /// </summary>
    [Fact]
    public async Task A_long_search_is_repeated_in_time_and_not_with_every_change()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
        var search = new Search(1) { Before = _ => { clock.Now += TimeSpan.FromSeconds(48); return Task.CompletedTask; } };
        var first = await SharedAsync(cache, "0", search);
        for (var minute = 1; minute <= 3; minute++)
        {
            clock.Now += TimeSpan.FromSeconds(59);
            Assert.Same(first, await SharedAsync(cache, $"{minute}", search));
        }

        Assert.Equal(1, search.Searched);
        clock.Now += TimeSpan.FromSeconds(10);
        var gate = new TaskCompletionSource();
        search.Before = _ => gate.Task;
        Assert.Same(first, await SharedAsync(cache, "4", search));
        Assert.Same(first, await SharedAsync(cache, "4", search));
        gate.SetResult();
        await UntilAsync(async () => !ReferenceEquals(first, await SharedAsync(cache, "4", search)));
        Assert.Equal(2, search.Searched);
    }

    /// <summary>One part fails once: it alone is searched for again, and the answer is whole. Until then the old answer serves.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(PermitTaskPlacesCache.Attempts - 1)]
    public async Task A_part_that_fails_is_repeated_alone_and_the_answer_is_whole(int failures)
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { RepeatAfter = TimeSpan.Zero, Patience = Long };
        var old = await SharedAsync(cache);
        var left = failures;
        var seen = new List<PermitTaskIndex?>();
        var search = new Search(5)
        {
            Before = async part =>
            {
                seen.Add(await SharedAsync(cache, search: new Search(1)));
                if (part == 3 && left-- > 0)
                {
                    throw new TimeoutException("this part took too long");
                }
            },
        };

        var found = await SharedAsync(cache, search: search, outdated: old);

        Assert.Equal([1L, 2, 3, 4, 5], found!.Permits.Select(p => p.Id));
        Assert.All(found.Permits, p => Assert.Equal(p.Id, found.Kinds[Assert.Single(p.Places)].DocumentId));
        Assert.Equal(5 + failures, search.Searched);
        Assert.Equal(5 + failures, seen.Count);
        Assert.All(seen, s => Assert.Same(old, s));
    }

    /// <summary>A part fails again and again: no half answer, the old one serves until its end, and the database is not asked again for a minute.</summary>
    [Fact]
    public async Task A_search_that_failed_gives_no_half_answer_and_rests_for_a_minute()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { RepeatAfter = TimeSpan.Zero, Patience = Long };
        var old = await SharedAsync(cache);
        var search = new Search(3) { Before = part => part == 2 ? throw new TimeoutException("too long") : Task.CompletedTask };
        Assert.Null(await SharedAsync(cache, search: search, outdated: old));
        Assert.Equal(1 + PermitTaskPlacesCache.Attempts, search.Searched);
        Assert.Same(old, await SharedAsync(cache, search: search));

        clock.Now += PermitTaskPlacesCache.Grace - TimeSpan.FromSeconds(1);
        Assert.Null(await SharedAsync(cache, search: search, outdated: old));
        Assert.Equal(1 + PermitTaskPlacesCache.Attempts, search.Searched);
        clock.Now += TimeSpan.FromSeconds(1);
        search.Before = _ => Task.CompletedTask;
        Assert.Equal(3, (await SharedAsync(cache, search: search, outdated: old))!.Permits.Count);
    }

    /// <summary>A search of a minute: who asks is told soon that the number is not known, and the search goes on without them. A look takes its turn between two parts.</summary>
    [Fact]
    public async Task Nobody_waits_for_a_long_search_and_it_goes_on_by_itself()
    {
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = TimeSpan.FromMilliseconds(20) };
        var gates = Enumerable.Range(1, 2).Select(_ => new TaskCompletionSource()).ToList();
        var search = new Search(2) { Before = part => gates[part - 1].Task };
        using var gone = new CancellationTokenSource();
        var leaves = cache.GetSharedAsync(new PermitTaskQuestion([1], Day, Day), State, search, null, gone.Token);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaves);
        Assert.Null(await SharedAsync(cache, search: search));

        cache.Patience = Long;
        var look = OwnAsync(cache, "a");
        gates[0].SetResult();
        Assert.NotNull(await look);
        gates[1].SetResult();
        await UntilAsync(async () => await SharedAsync(cache, search: search) is not null);
        Assert.Equal(2, search.Searched);
    }

    /// <summary>A slow part has its turn: a look waits for its own no longer than for the shared search, and then does not begin at all.</summary>
    [Fact]
    public async Task A_look_does_not_wait_behind_a_slow_part()
    {
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = TimeSpan.FromMilliseconds(20) };
        var gate = new TaskCompletionSource();
        var search = new Search(1) { Before = _ => gate.Task };
        Assert.Null(await SharedAsync(cache, search: search));
        var looks = 0;
        Task<PermitTaskLook> LookAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref looks);
            return Task.FromResult(Look(1));
        }

        Assert.Null(await cache.GetOwnAsync("a", State, LookAsync, CancellationToken.None).WaitAsync(Long));

        cache.Patience = Long;
        gate.SetResult();
        Assert.NotNull(await SharedAsync(cache, search: search));
        Assert.Equal(0, looks);
    }

    /// <summary>One permit is too big for a part, so the shared search fails each time: until the next one every reader has the look of their own, however many ask.</summary>
    [Fact]
    public async Task While_the_shared_search_rests_after_a_failure_each_reader_is_looked_at_alone()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { RepeatAfter = TimeSpan.Zero, Patience = Long };
        for (var i = 1; i < PermitTaskPlacesCache.SetsForShared; i++)
        {
            Assert.NotNull(await OwnAsync(cache, $"q{i}"));
        }

        Assert.Null(await OwnAsync(cache, "a"));
        Assert.Null(await SharedAsync(cache, search: new Search(1) { Before = _ => throw new TimeoutException("too long") }));

        Assert.NotNull(await OwnAsync(cache, "a"));
        Assert.NotNull(await OwnAsync(cache, "b"));
        clock.Now += PermitTaskPlacesCache.Grace;
        Assert.Null(await OwnAsync(cache, "c"));
        Assert.NotNull(await SharedAsync(cache));
    }

    /// <summary>The look of one reader ran into the limit of a command: the next would too, and the shared search goes in small parts.</summary>
    [Fact]
    public async Task After_a_look_that_failed_after_a_long_time_the_shared_places_are_asked()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
        Assert.Null(await cache.GetOwnAsync(
            "a",
            State,
            _ =>
            {
                clock.Now += TimeSpan.FromSeconds(60);
                throw new TimeoutException("too long");
            },
            CancellationToken.None));

        Assert.Null(await OwnAsync(cache, "b"));
        clock.Now += PermitTaskPlacesCache.Lifetime;
        Assert.NotNull(await OwnAsync(cache, "b"));
    }

    /// <summary>The parts of a search name different documents of the same project, template and owner: one of them stands for all, as in one search.</summary>
    [Fact]
    public void One_document_stands_for_the_others_in_all_parts()
    {
        var index = new PermitTaskIndex.Builder();
        index.AddPart(Part(1, (10, 7, 1), (20, null, 1), (30, 8, 1)));
        index.AddPart(Part(2, (11, 7, 1), (21, null, 1), (31, 7, 2)));
        index.AddPart(Part(3, (9, 7, 1)));
        var found = index.Build();

        Assert.Equal(["10,20,30", "10,21,31", "10"], found.Permits.Select(p => string.Join(',', p.Places.Select(k => found.Kinds[k].DocumentId))));
        Assert.Equal(5, found.Kinds.Count);

        static PermitTaskPart Part(long permit, params (long Document, int? Owner, int Template)[] places) => new(
            [new PermitTaskPermit(permit, 1, "P", Day, [])],
            [.. places.Select(p => new PermitTaskPartPlace(permit, new PermitTaskPlaceKind(1, p.Document, 202601, 5, p.Owner ?? 0, p.Owner is not null), p.Template))]);
    }

    /// <summary>One document stands for all, but which one holds the permit is kept for each: that one may get another owner alone.</summary>
    [Fact]
    public void The_holder_of_a_permit_stays_its_holder_in_all_parts()
    {
        var index = new PermitTaskIndex.Builder();
        foreach (var (permit, document) in new[] { (1L, 10L), (2L, 11L), (3L, 12L) })
        {
            index.AddPart(new PermitTaskPart(
                [new PermitTaskPermit(permit, 1, "P", Day, [])],
                [new PermitTaskPartPlace(permit, new PermitTaskPlaceKind(1, document, 202601, 5, 7, IsShared: true, document), 1)]));
        }

        Assert.Equal([(10L, 10L), (10L, 11L), (10L, 12L)], index.Build().Kinds.Select(k => (k.DocumentId, k.HolderId)));
    }

    [Fact]
    public async Task The_oldest_looks_go_when_there_is_no_room_and_a_huge_one_is_not_kept()
    {
        var one = await SizeAsync(4);
        using var cache = new PermitTaskPlacesCache(new Clock(), maxBytes: (one * 2) + 10) { Patience = Long };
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
        using var cache = new PermitTaskPlacesCache(new Clock(), maxBytes: await SizeAsync(4)) { Patience = Long };
        await OwnAsync(cache, "a", 4);
        var shared = await SharedAsync(cache, search: new Search(100));

        Assert.Same(shared, await SharedAsync(cache));
        Assert.InRange(cache.BytesHeld, 100 * 120, 100 * 200);
    }

    /// <summary>Shared places that are larger than the whole memory leave the looks a tenth of it: an exact answer is kept, the oldest go first.</summary>
    [Fact]
    public async Task Shared_places_that_fill_the_memory_leave_room_for_the_exact_answer_of_a_reader()
    {
        var one = await SizeAsync(1);
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock, maxBytes: one * 25) { Patience = Long };
        await SharedAsync(cache, search: new Search(100));
        var shared = cache.BytesHeld;
        Assert.True(shared > one * 25);

        var exact = Look(1);
        cache.Replace("a", State, exact, clock.Now);
        Assert.Same(exact, await OwnAsync(cache, "a"));

        cache.Replace("huge", State, Look(3), clock.Now);
        cache.Replace("b", State, Look(1), clock.Now);
        Assert.Same(exact, await OwnAsync(cache, "a"));
        cache.Replace("c", State, Look(1), clock.Now);
        Assert.Null(await OwnAsync(cache, "a"));
        Assert.Equal(shared + (one * 2), cache.BytesHeld);
    }

    /// <summary>
    /// The shared places are larger than their limit: the search stops at the part that is one too many, nothing of it is kept, the log says so once, every reader
    /// has the look of their own however many ask, and there is no new search for five minutes.
    /// </summary>
    [Fact]
    public async Task Shared_places_over_their_limit_are_not_kept_and_not_searched_for_again_for_five_minutes()
    {
        var clock = new Clock();
        var log = new HeardLog();
        using var cache = new PermitTaskPlacesCache(clock, maxSharedBytes: 10_000, logger: log) { Patience = Long };
        var search = new Search(100);
        Assert.Null(await SharedAsync(cache, search: search));
        Assert.InRange(search.Searched, 2, 40);
        Assert.Equal(0, cache.BytesHeld);
        var searched = search.Searched;

        clock.Now += PermitTaskPlacesCache.Lifetime - TimeSpan.FromSeconds(1);
        for (var i = 0; i < PermitTaskPlacesCache.SetsForShared * 2; i++)
        {
            Assert.NotNull(await OwnAsync(cache, $"q{i}"));
        }

        Assert.Null(await SharedAsync(cache, search: search));
        Assert.Equal(searched, search.Searched);
        Assert.Contains("more than", Assert.Single(log.Lines), StringComparison.Ordinal);

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.NotNull(await SharedAsync(cache, search: new Search(2)));
    }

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
        var before = GC.GetTotalMemory(forceFullCollection: true);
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
        var taken = GC.GetTotalMemory(forceFullCollection: true) - before;
        Assert.InRange(taken, Limit / 2, Limit * 11 / 10);
        Assert.True(next.Bytes * 2 < taken);
        GC.KeepAlive(serving);
        GC.KeepAlive(builder);
    }

    /// <summary>A part is there as a whole while it is added: the same place a hundred thousand times is one place in the answer, and its part takes megabytes.</summary>
    [Fact]
    public void The_limit_counts_the_part_that_is_being_added()
    {
        var kind = new PermitTaskPlaceKind(1, 10, 202601, 5);
        var (large, small) = (new PermitTaskIndex.Builder(), new PermitTaskIndex.Builder());
        small.AddPart(new PermitTaskPart([new PermitTaskPermit(1, 1, "P", Day, [])], [new PermitTaskPartPlace(1, kind, 1)]));
        large.AddPart(new PermitTaskPart([new PermitTaskPermit(1, 1, "P", Day, [])], Enumerable.Repeat(new PermitTaskPartPlace(1, kind, 1), 100_000).ToArray()));
        Assert.InRange(small.BytesAtMost, 1, 5_000);
        Assert.InRange(large.BytesAtMost - (100_000 * sizeof(int) * 3), 3_000_000, 8_000_000);
    }

    /// <summary>The limit in the program is the one of the settings.</summary>
    [Fact]
    public void The_limit_of_the_shared_places_is_the_one_of_the_settings()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Ecr.sln")))
        {
            folder = Path.GetDirectoryName(folder)!;
        }

        using var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "src", "Ecr.Api", "appsettings.json")));
        Assert.Equal(
            PermitTaskPlacesCache.DefaultMaxSharedMegabytes, settings.RootElement.GetProperty("Cache").GetProperty("PermitTaskPlacesMaxMegabytes").GetInt32());
    }

    /// <summary>Nobody asks any more: what has ended leaves the memory, and what has not stays until its end.</summary>
    [Fact]
    public async Task What_has_ended_leaves_the_memory_when_nobody_asks()
    {
        var clock = new Clock();
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
        await SharedAsync(cache, search: new Search(10));
        clock.Now += TimeSpan.FromMinutes(1);
        cache.Replace("a", State, Look(1), clock.Now);
        var all = cache.BytesHeld;

        clock.Now += PermitTaskPlacesCache.Lifetime - TimeSpan.FromMinutes(1);
        clock.Fire();
        Assert.InRange(cache.BytesHeld, 1, all - 1);
        clock.Now += TimeSpan.FromMinutes(1);
        clock.Fire();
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
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = Long };
        cache.Replace("a", State, new PermitTaskLook(index, [], []), DateTimeOffset.UnixEpoch.AddYears(56));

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
        using var cache = new PermitTaskPlacesCache(clock) { Patience = Long };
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
        using var cache = new PermitTaskPlacesCache(new Clock(), maxBytes: 100_000) { Patience = Long };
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
        using var cache = new PermitTaskPlacesCache(new Clock()) { Patience = Long };
        await OwnAsync(cache, "a", permits);
        return cache.BytesHeld;
    }

    private static Task<PermitTaskLook?> OwnAsync(PermitTaskPlacesCache cache, string question, int permits = 1, string state = State)
        => cache.GetOwnAsync(question, state, _ => Task.FromResult(Look(permits)), CancellationToken.None);

    private static Task<PermitTaskIndex?> SharedAsync(
        PermitTaskPlacesCache cache, string state = State, Search? search = null, PermitTaskIndex? outdated = null, DateOnly? day = null)
        => cache.GetSharedAsync(new PermitTaskQuestion([1], day ?? Day, Day), state, search ?? new Search(1), outdated, CancellationToken.None);

    private static async Task UntilAsync(Func<Task<bool>> isSo)
    {
        for (var i = 0; !await isSo(); i++)
        {
            Assert.True(i < 1_000, "This did not happen in ten seconds.");
            await Task.Delay(10);
        }
    }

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

    /// <summary>A search with a permit in each part, its document of the same number.</summary>
    private sealed class Search(int parts) : IPermitTaskSearch
    {
        private int _searched;

        /// <summary>What happens before the answer of a part.</summary>
        public Func<int, Task> Before { get; set; } = _ => Task.CompletedTask;

        /// <summary>Parts searched for, the repeated ones too.</summary>
        public int Searched => Volatile.Read(ref _searched);

        public Task<IReadOnlyList<IReadOnlyList<long>>> SplitAsync(PermitTaskQuestion question, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<IReadOnlyList<long>>>([.. Enumerable.Range(1, parts).Select(i => new long[] { i })]);

        public async Task<PermitTaskPart> SearchAsync(PermitTaskQuestion question, IReadOnlyList<long> permits, CancellationToken ct)
        {
            Interlocked.Increment(ref _searched);
            var permit = Assert.Single(permits);
            await Before((int)permit);
            return new PermitTaskPart(
                [new PermitTaskPermit(permit, 1, "P", Day, [])], [new PermitTaskPartPlace(permit, new PermitTaskPlaceKind(1, permit, null, null), 1)]);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        /// <summary>The timer that was set last is due.</summary>
        public void Fire() => _due!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _due = () => callback(state);
            return new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
        }

        private Action? _due;
    }

    private sealed class HeardLog : Microsoft.Extensions.Logging.ILogger<PermitTaskPlacesCache>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }
}
