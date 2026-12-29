using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Intents of a caller that queues the recalculation itself: closed by it, or dispatched when it does not come back.</summary>
public sealed partial class RecalcOutboxTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-D")]
    public async Task Caller_that_queued_the_recalculation_closes_its_intents_also_after_two_writes_of_the_same_work()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler();
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: true, handler);

        List<RecalcIntentTicket> held = [.. await StoreAsync(db, outbox, [], "a", "b")];
        held.AddRange(await StoreAsync(db, outbox, held, "a"));
        Assert.Equal(2, await CountAsync("DispatchedAt IS NULL"));
        await outbox.DoneByCallerAsync(held, CancellationToken.None);

        Assert.Equal(0, await CountAsync("DispatchedAt IS NULL"));
        clock.Advance(RecalcOutbox.CallerGrace);
        Assert.Equal(0, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Caller_that_does_not_come_back_is_replaced_by_the_dispatcher_after_its_time()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler();
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: true, handler);

        await StoreAsync(db, outbox, [], "a");

        Assert.Equal(0, await outbox.DispatchOnceAsync(CancellationToken.None));
        clock.Advance(RecalcOutbox.CallerGrace);
        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    /// <summary>
    /// The recalculation of the first change may have started before the second change was written: whoever closes its intent must not
    /// close the work of the other one.
    /// </summary>
    /// <param name="alone">The other change stores one intent (<c>AddAsync</c>, as the move to another template version), or parts of a caller.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-D")]
    public async Task Caller_does_not_close_an_intent_into_which_another_change_has_written(bool alone)
    {
        await ClearAsync();
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist: true, new CountingHandler());

        var first = await StoreAsync(db, outbox, [], "a");
        Assert.Single(first);
        if (alone)
        {
            RecalcIntentRef other = default;
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async t => other = await outbox.AddAsync(Work("a"), t), CancellationToken.None);
            Assert.Equal(first[0].Id, other.Id);
        }
        else
        {
            Assert.Empty(await StoreAsync(db, outbox, [], "a"));
        }

        await outbox.DoneByCallerAsync(first, CancellationToken.None);

        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
    }

    /// <summary>
    /// The dispatcher stores a part that a caller holds already: nobody comes back for it any more, so it does not wait for the time of the caller.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G06")]
    public async Task A_part_of_a_caller_that_is_due_for_another_change_does_not_wait_for_the_caller()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler();
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: true, handler);
        var held = await StoreAsync(db, outbox, [], "a");

        await new UnitOfWork(db).ExecuteInTransactionAsync(
            t => outbox.AddDueAsync(CountingHandler.TestKind, [Work("a")], t), CancellationToken.None);
        await outbox.DoneByCallerAsync(held, CancellationToken.None);

        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    private static RecalcIntent Work(string key) => new(CountingHandler.TestKind, key, $$"""{"work":"{{key}}"}""");

    private static async Task<IReadOnlyList<RecalcIntentTicket>> StoreAsync(
        EcrDbContext db, RecalcOutbox outbox, IReadOnlyCollection<RecalcIntentTicket> held, params string[] keys)
    {
        IReadOnlyList<RecalcIntentTicket> stored = [];
        await new UnitOfWork(db).ExecuteInTransactionAsync(
            async t => stored = await outbox.AddForCallerAsync(
                CountingHandler.TestKind, [.. keys.Select(Work)], held, t),
            CancellationToken.None);
        return stored;
    }
}
