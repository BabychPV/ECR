using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal step 1 (foundation): <c>itg.RecalcOutbox</c> — the intent is atomic with the change, a failed
/// enqueue is retried within the bound (AC-1), every intent is dispatched exactly once (AC-D), and the cost of a dispatcher
/// cycle is one statement plus two per DUE intent (AC-P; the handlers — <c>RecalcOutboxRealHandlersTests</c>).
/// </summary>
/// <remarks>
/// ⚠ Real SQL Server, both queue modes (<c>enlist</c> — the queue in the database: claim, enqueue and mark in one
/// transaction; otherwise Quartz: enqueue, then mark). The database is shared by the collection, so each test starts from
/// an empty outbox.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class RecalcOutboxTests(SqlServerFixture sql)
{
    private static readonly DateTime Start = new(2031, 5, 6, 7, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Intent_outside_a_transaction_is_refused()
    {
        await ClearAsync();
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist: false, new CountingHandler());

        await Assert.ThrowsAsync<InvalidOperationException>(() => outbox.AddAsync(Intent("a"), CancellationToken.None));
        Assert.Equal(0, await CountAsync("1 = 1"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Intent_rolls_back_with_the_change_and_same_pending_intents_merge()
    {
        await ClearAsync();
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist: false, new CountingHandler());
        var uow = new UnitOfWork(db);

        // The change fails after the intent: neither stays.
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync(
            async t =>
            {
                await outbox.AddAsync(Intent("rolled-back"), t);
                throw new InvalidOperationException("the change failed");
            },
            CancellationToken.None));
        Assert.Equal(0, await CountAsync("1 = 1"));

        // Two changes with the same intent while it waits: one row.
        RecalcIntentRef first = default, second = default;
        await uow.ExecuteInTransactionAsync(async t => first = await outbox.AddAsync(Intent("same"), t), CancellationToken.None);
        await uow.ExecuteInTransactionAsync(async t => second = await outbox.AddAsync(Intent("same"), t), CancellationToken.None);
        Assert.Equal(first, second);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
    }

    /// <summary>
    /// A waiting row that cannot be read is never done by itself. A new change with the same key joins it and brings a payload that can be
    /// read; otherwise the new change would be lost with it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task New_change_replaces_the_unreadable_payload_it_joins()
    {
        await ClearAsync();
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist: false, new CountingHandler());
        Task AddAsync(string payload) => new UnitOfWork(db).ExecuteInTransactionAsync(
            t => outbox.AddAsync(new RecalcIntent(CountingHandler.TestKind, "same", payload), t), CancellationToken.None);

        await AddAsync("not json");
        await AddAsync("{\"a\":1}");

        Assert.Equal(1, await CountAsync("1 = 1"));
        Assert.Equal(1, await CountAsync("JSON_VALUE(CASE WHEN ISJSON(PayloadJson) = 1 THEN PayloadJson END, '$.a') = '1'"));
    }

    /// <summary>A part stored again while it waits keeps its place and its first moment, and gets a moment of the second change.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Merged_part_differs_from_the_one_a_running_recalculation_has_seen()
    {
        await ClearAsync();
        await using var db = Context();
        var clock = new TestClock(Start);
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        var intent = new RecalcIntent(CountingHandler.TestKind, "same", "{\"a\":1}");
        Task AddAsync() => new UnitOfWork(db).ExecuteInTransactionAsync(t => outbox.AddDueAsync(intent.Kind, [intent], t), CancellationToken.None);

        await AddAsync();
        Assert.Equal(1, await CountAsync("JSON_VALUE(PayloadJson, '$.changedAt') IS NULL"));

        clock.Advance(TimeSpan.FromMinutes(10));
        await AddAsync();

        Assert.Equal(1, await CountAsync("1 = 1"));
        Assert.Equal(1, await CountAsync("CreatedAt = '2031-05-06T07:00:00' AND JSON_VALUE(PayloadJson, '$.changedAt') IS NOT NULL AND JSON_VALUE(PayloadJson, '$.a') = '1'"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-D")]
    public async Task Same_intent_dispatched_twice_gives_one_enqueue(bool enlist)
    {
        await ClearAsync();
        var handler = new CountingHandler();
        await using var db = Context();
        var outbox = Outbox(db, new TestClock(Start), enlist, handler);
        var intent = await AddCommittedAsync(db, outbox, "twice");

        var first = await outbox.DispatchNowAsync(intent, CancellationToken.None);
        var second = await outbox.DispatchNowAsync(intent, CancellationToken.None);
        var cycle = await outbox.DispatchOnceAsync(CancellationToken.None);

        Assert.True(first?.Done);
        Assert.Null(second);
        Assert.Equal(0, cycle);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NOT NULL AND ClaimedUntil IS NULL"));
    }

    /// <summary>AC-1 (foundation): the enqueue fails once after the commit; the cycle enqueues it within 2 minutes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Failed_enqueue_after_commit_is_dispatched_within_the_bound(bool enlist)
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler { FailTimes = 1 };
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist, handler);
        var intent = await AddCommittedAsync(db, outbox, "fails-once");

        var fast = await outbox.DispatchNowAsync(intent, CancellationToken.None);
        Assert.False(fast?.Done);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND Attempts = 1 AND LastError IS NOT NULL"));

        // Cycles every 5 s of the fake clock, as the hosted loop does; the first one is still inside the backoff.
        var waited = TimeSpan.Zero;
        var dispatched = 0;
        while (dispatched == 0 && waited < TimeSpan.FromMinutes(2))
        {
            clock.Advance(RecalcOutboxService.Interval);
            waited += RecalcOutboxService.Interval;
            dispatched = await outbox.DispatchOnceAsync(CancellationToken.None);
        }

        Assert.Equal(1, dispatched);
        Assert.True(waited <= TimeSpan.FromSeconds(10), $"dispatched after {waited}");
        Assert.Equal(2, handler.Calls);
        Assert.Equal(1, await CountAsync("DispatchedAt IS NOT NULL AND LastError IS NULL"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-D")]
    public async Task Two_dispatchers_at_once_dispatch_every_intent_once()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler { Delay = TimeSpan.FromMilliseconds(20) };
        await using (var setup = Context())
        {
            var outbox = Outbox(setup, clock, enlist: true, handler);
            for (var i = 0; i < 30; i++)
            {
                await AddCommittedAsync(setup, outbox, $"concurrent-{i}");
            }
        }

        clock.Advance(RecalcOutbox.FastPathGrace);
        await using var dbA = Context();
        await using var dbB = Context();
        var results = await Task.WhenAll(
            Outbox(dbA, clock, enlist: true, handler).DispatchOnceAsync(CancellationToken.None),
            Outbox(dbB, clock, enlist: false, handler).DispatchOnceAsync(CancellationToken.None));

        Assert.Equal(30, results.Sum());
        Assert.Equal(30, handler.Calls);
        Assert.Equal(0, await CountAsync("DispatchedAt IS NULL"));
    }

    /// <summary>AC-P: an idle cycle is one statement, however many intents wait for their time; a due intent adds two.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Cycle_is_one_statement_plus_two_per_due_intent(bool enlist)
    {
        Assert.Equal(1, await StatementsOfOneCycleAsync(RecalcOutbox.BatchSize, enlist, due: false));
        Assert.Equal(1 + 2, await StatementsOfOneCycleAsync(1, enlist, due: true));
        Assert.Equal(1 + (2 * RecalcOutbox.BatchSize), await StatementsOfOneCycleAsync(RecalcOutbox.BatchSize, enlist, due: true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Purge_deletes_only_dispatched_intents_older_than_the_retention()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        var old = await AddCommittedAsync(db, outbox, "old");
        await outbox.DispatchNowAsync(old, CancellationToken.None);
        await AddCommittedAsync(db, outbox, "pending");

        clock.Advance(RecalcOutbox.Retention + TimeSpan.FromMinutes(1));

        // Jobs:RecalcOutbox:RetentionDays: a longer retention keeps what the default would delete.
        Assert.Equal(0, await outbox.PurgeAsync(RecalcOutbox.Retention * 2, CancellationToken.None));
        Assert.Equal(1, await outbox.PurgeAsync(CancellationToken.None));
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
        Assert.Equal(0, await CountAsync("DispatchedAt IS NOT NULL"));
    }

    private async Task<int> StatementsOfOneCycleAsync(int pending, bool enlist, bool due)
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        var handler = new CountingHandler();
        await using (var setup = Context())
        {
            var writer = Outbox(setup, clock, enlist, handler);
            for (var i = 0; i < pending; i++)
            {
                await AddCommittedAsync(setup, writer, $"cost-{i}");
            }
        }

        if (due)
        {
            clock.Advance(RecalcOutbox.FastPathGrace);
        }

        var counter = new CommandCounter();
        await using var db = Context(counter);
        Assert.Equal(
            due ? pending : 0, await Outbox(db, clock, enlist, handler, counter).DispatchOnceAsync(CancellationToken.None));
        return counter.Count;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private RecalcOutbox Outbox(
        EcrDbContext db, TestClock clock, bool enlist, CountingHandler handler, IInterceptor? interceptor = null)
        => new(db, Scopes(enlist, _ => handler, interceptor), clock);

    /// <summary>Scopes as the product has them: every dispatch gets its own context, unit of work and handlers.</summary>
    private IServiceScopeFactory Scopes(bool enlist, Func<EcrDbContext, IRecalcIntentHandler> handler, IInterceptor? interceptor)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(enlist);
        return new ServiceCollection()
            .AddScoped(_ => interceptor is null ? Context() : Context(interceptor))
            .AddScoped<IUnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<EcrDbContext>()))
            .AddSingleton(jobs)
            .AddScoped(sp => handler(sp.GetRequiredService<EcrDbContext>()))
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
    }

    private static RecalcIntent Intent(string key) => new(CountingHandler.TestKind, key, $"\"{key}\"");

    private static async Task<RecalcIntentRef> AddCommittedAsync(EcrDbContext db, RecalcOutbox outbox, string key)
    {
        RecalcIntentRef intent = default;
        await new UnitOfWork(db).ExecuteInTransactionAsync(async t => intent = await outbox.AddAsync(Intent(key), t), CancellationToken.None);
        return intent;
    }

    private async Task ClearAsync()
    {
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM itg.RecalcOutbox;");
    }

    /// <param name="where">Fixed predicate text of the test itself (no input).</param>
    private async Task<int> CountAsync(string where)
    {
        await using var db = Context();
        var sqlText = "SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE " + where;
        return await db.Database.SqlQueryRaw<int>(sqlText).SingleAsync();
    }

    /// <summary>Handler that counts its calls and fails the first <see cref="FailTimes"/> of them.</summary>
    private sealed class CountingHandler : IRecalcIntentHandler
    {
        public const string TestKind = "TestKind";

        private int _calls;

        public int FailTimes { get; init; }

        public TimeSpan Delay { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public string Kind => TestKind;

        public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            return call <= FailTimes ? throw new InvalidOperationException("injected enqueue failure") : new RecalcIntentOutcome(true);
        }
    }

    /// <summary>Counts the SQL statements the context sends.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
