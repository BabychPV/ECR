using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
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
            Assert.Single(await StoreAsync(db, outbox, [], "a"));
        }

        await outbox.DoneByCallerAsync(first, CancellationToken.None);

        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
    }

    /// <summary>
    /// F439: two changes one after the other ask for the same work. The recalculation of the second does the work of both, so the second closes the
    /// intent. Nobody could close it before, and a minute later everything was calculated once more.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F439")]
    public async Task The_second_caller_with_the_same_work_closes_the_intent_of_both()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler();
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: true, handler);

        var first = await StoreAsync(db, outbox, [], "a");
        var second = await StoreAsync(db, outbox, [], "a");
        var third = await StoreAsync(db, outbox, [], "a");
        await outbox.DoneByCallerAsync(first, CancellationToken.None);
        await outbox.DoneByCallerAsync(second, CancellationToken.None);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
        await outbox.DoneByCallerAsync(third, CancellationToken.None);

        Assert.Equal(0, await CountAsync("DispatchedAt IS NULL"));
        clock.Advance(RecalcOutbox.CallerGrace);
        Assert.Equal(0, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    /// <summary>
    /// F439: two people edit different cells of one month, and the job of the first could not be queued. The intents are the same, document and month, but
    /// the job of the second calculates only its own cells: the intent of the first stays for the dispatcher.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F439")]
    public async Task An_edit_does_not_close_the_intent_of_an_edit_of_other_cells()
    {
        await ClearAsync();
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(202601, columnCount: 2, rowCount: 2);
        CalculationTarget[] month = [new(document.DocumentId, new PeriodKey(202601))];
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist: true, new CountingHandler());

        IReadOnlyList<RecalcIntentTicket> first = [], second = [];
        await new UnitOfWork(db).ExecuteInTransactionAsync(async t => first = await outbox.HoldForCallerAsync(month, t), CancellationToken.None);
        await new UnitOfWork(db).ExecuteInTransactionAsync(async t => second = await outbox.HoldForCallerAsync(month, t), CancellationToken.None);
        await outbox.DoneByCallerAsync(second, CancellationToken.None);

        Assert.Single(first);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
        await ClearAsync();
    }

    /// <summary>F439: what the dispatcher is to do itself, or what asked for other work under the same key, is not closed by a later caller.</summary>
    /// <param name="due">The earlier part is the dispatcher's own; otherwise a caller stored other work.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F439")]
    public async Task A_caller_does_not_close_what_it_took_over_from_the_dispatcher_or_from_other_work(bool due)
    {
        await ClearAsync();
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist: true, new CountingHandler());
        var earlier = Work("a") with { PayloadJson = due ? Work("a").PayloadJson : """{"work":"other"}""" };
        await new UnitOfWork(db).ExecuteInTransactionAsync(
            async t =>
            {
                if (due)
                {
                    await outbox.AddDueAsync(CountingHandler.TestKind, [earlier], t);
                }
                else
                {
                    await outbox.AddForCallerAsync(CountingHandler.TestKind, [earlier], [], t);
                }
            },
            CancellationToken.None);

        Assert.Empty(await StoreAsync(db, outbox, [], "a"));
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
