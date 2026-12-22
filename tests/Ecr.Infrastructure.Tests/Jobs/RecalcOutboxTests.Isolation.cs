using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: one intent never holds back the others — not by the merge index, not by a failing mark, not by
/// what its handler left in the change tracker.
/// </summary>
public sealed partial class RecalcOutboxTests
{
    /// <summary>
    /// Quartz: X is claimed, the same change happens again (Y, same key, allowed while X is claimed), then X fails. Two pending
    /// unclaimed rows of one key would violate <c>UX_RecalcOutbox_Dedup</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_intent_with_a_waiting_twin_does_not_stop_the_batch()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var served = new List<string>();
        var addTwin = true;
        async Task Handle(EcrDbContext _, string key)
        {
            if (key == "x" && addTwin)
            {
                addTwin = false;
                await using var other = Context();
                await AddCommittedAsync(other, IsolationOutbox(other, clock, enlist: false, Handle), "x");
                throw new InvalidOperationException("injected enqueue failure");
            }

            served.Add(key);
        }

        await using var db = Context();
        var outbox = IsolationOutbox(db, clock, enlist: false, Handle);
        await AddCommittedAsync(db, outbox, "x");
        await AddCommittedAsync(db, outbox, "z");
        clock.Advance(RecalcOutbox.FastPathGrace);

        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(["z"], served);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND DedupKey = 'x' AND ClaimedUntil IS NULL"));
        Assert.Equal(1, await CountAsync("DispatchedAt IS NOT NULL AND DedupKey = 'x' AND LastError LIKE 'Superseded%'"));

        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(["z", "x"], served);
        Assert.Equal(0, await CountAsync("DispatchedAt IS NULL"));
    }

    /// <summary>The «failed» mark of one intent throws (connection lost, deadlock): the next intents are still dispatched.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failing_mark_of_one_intent_does_not_stop_the_others(bool enlist)
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var served = new List<string>();
        await using var setup = Context();
        var bad = await AddCommittedAsync(setup, IsolationOutbox(setup, clock, enlist, (_, _) => Task.CompletedTask), "bad");
        await AddCommittedAsync(setup, IsolationOutbox(setup, clock, enlist, (_, _) => Task.CompletedTask), "good");
        clock.Advance(RecalcOutbox.FastPathGrace);

        var failMark = new FailMark(bad.Id);
        await using var db = Context(failMark);
        var outbox = IsolationOutbox(
            db, clock, enlist,
            (_, key) =>
            {
                if (key == "bad")
                {
                    throw new InvalidOperationException("injected enqueue failure");
                }

                served.Add(key);
                return Task.CompletedTask;
            },
            failMark);

        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(["good"], served);
        Assert.True(failMark.Hits > 0);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND DedupKey = 'bad'"));
    }

    /// <summary>
    /// A handler fails in <c>SaveChanges</c> and leaves the bad entity tracked: the handler of the next intent must not save it
    /// again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Tracked_leftovers_of_a_failed_handler_do_not_fail_the_next_intent(bool enlist)
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = IsolationOutbox(
            db, clock, enlist,
            async (context, key) =>
            {
                if (key == "bad")
                {
                    context.ApprovalStates.Add(new ApprovalState(documentId: -1, sheetDefId: -1, periodKey: 209901));
                }

                await context.SaveChangesAsync();
            });
        await AddCommittedAsync(db, outbox, "bad");
        await AddCommittedAsync(db, outbox, "good");
        clock.Advance(RecalcOutbox.FastPathGrace);

        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(1, await CountAsync("DispatchedAt IS NOT NULL AND DedupKey = 'good' AND Attempts = 1"));
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND DedupKey = 'bad' AND Attempts = 1 AND LastError IS NOT NULL"));
    }

    private EcrDbContext Context(IInterceptor interceptor)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(interceptor).Options);

    private RecalcOutbox IsolationOutbox(
        EcrDbContext db, TestClock clock, bool enlist, Func<EcrDbContext, string, Task> handle, IInterceptor? interceptor = null)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(enlist);
        return new RecalcOutbox(db, new UnitOfWork(db), jobs, [new KeyHandler(db, handle)], clock);
    }

    /// <summary>Handler over the context of the dispatch; the intent payload is its key.</summary>
    private sealed class KeyHandler(EcrDbContext db, Func<EcrDbContext, string, Task> handle) : IRecalcIntentHandler
    {
        public string Kind => CountingHandler.TestKind;

        public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
        {
            await handle(db, payloadJson.Trim('"'));
            return new RecalcIntentOutcome(true);
        }
    }

    /// <summary>Throws instead of the «failed» mark of one intent.</summary>
    private sealed class FailMark(long id) : DbCommandInterceptor
    {
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.Parameters.Contains("@error") && Equals(command.Parameters["@id"].Value, id))
            {
                Hits++;
                throw new InvalidOperationException("injected: the mark failed");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
