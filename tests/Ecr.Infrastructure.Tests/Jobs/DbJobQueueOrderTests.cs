// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueOrderTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-queue, review N1: who waits how long for whom - the table "Who goes before whom" of the design (C2-QUEUE), on a real
/// queue. A press goes first; everything else stands in ONE line, oldest first, and a chain that gives up its slot goes to the
/// end of it. As soon as somebody's patience has run out, every running chain gives up its slot after the month, so with
/// <c>n</c> older jobs and <c>k</c> slots he waits at most <c>⌈n/k⌉</c> months - the same as when chains stopped every month.
/// </summary>
/// <remarks>
/// One turn of the loop is one month on every slot; how long a job has waited is written into its row, nothing is slept.
/// MUTATIONS: a claim pass that prefers cascades of a person's edit - red (OwnEdit: it never gets a turn); a yielding chain keeps its
/// place - red; a recalculation after an edit does not count as a waiter - red; chains between their steps count at once - red
/// (<see cref="Chains_between_their_steps_do_not_stop_each_other"/>).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DbJobQueueOrderTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const string Started = """{"year":2026,"chainAfter":202601}""";

    private const string SystemCascade = """{"year":2026,"cascadePeriods":[202603]}""";

    private const string PersonCascade = """{"year":2026,"cascadePeriods":[202603],"personEdit":true}""";

    private const string StartedPersonCascade = """{"year":2026,"cascadePeriods":[202603],"personEdit":true,"chainAfter":202601}""";

    /// <summary>The rule of a running chain: people at once, a system job after 30 s.</summary>
    private static readonly QueueYieldRule Rule = new(TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));

    /// <summary>Who waits.</summary>
    public enum Who
    {
        /// <summary>A person's press.</summary>
        Press,

        /// <summary>The recalculation after a person's own edit.</summary>
        OwnEdit,

        /// <summary>A cascade that a person's edit of a source caused.</summary>
        CascadeOfEdit,

        /// <summary>A cascade the system caused, 31 s old, not started.</summary>
        SystemCascade,

        /// <summary>A system chain between its steps, just over 10 minutes old.</summary>
        SystemChain,
    }

    /// <summary>
    /// The rows of the design's table. Before a person's work stand cascades of another person's edit, started and not started;
    /// before a system job - system chains between their steps, which alone would not stop each other.
    /// </summary>
    [Theory]
    [InlineData(Who.Press, 1, 40)]
    [InlineData(Who.Press, 2, 40)]
    [InlineData(Who.Press, 4, 40)]
    [InlineData(Who.Press, 8, 40)]
    [InlineData(Who.OwnEdit, 1, 40)]
    [InlineData(Who.OwnEdit, 2, 40)]
    [InlineData(Who.OwnEdit, 4, 200)]
    [InlineData(Who.OwnEdit, 8, 40)]
    [InlineData(Who.CascadeOfEdit, 1, 40)]
    [InlineData(Who.CascadeOfEdit, 2, 40)]
    [InlineData(Who.CascadeOfEdit, 4, 40)]
    [InlineData(Who.CascadeOfEdit, 8, 40)]
    [InlineData(Who.SystemCascade, 1, 40)]
    [InlineData(Who.SystemCascade, 2, 40)]
    [InlineData(Who.SystemCascade, 4, 40)]
    [InlineData(Who.SystemCascade, 8, 40)]
    [InlineData(Who.SystemChain, 1, 40)]
    [InlineData(Who.SystemChain, 2, 40)]
    [InlineData(Who.SystemChain, 4, 40)]
    [InlineData(Who.SystemChain, 8, 40)]
    public async Task Nobody_waits_longer_than_one_month_of_each_older_job(Who who, int ceiling, int older)
    {
        var next = who is Who.SystemCascade or Who.SystemChain ? Started : StartedPersonCascade;
        await InsertAsync(older / 2, "older", next, waitedSeconds: 1300, suffix: "-dependents");
        await InsertAsync(
            older - (older / 2), "older", next == Started ? Started : PersonCascade,
            waitedSeconds: who == Who.SystemCascade ? 300 : 1200, suffix: "-dependents");
        await using var host = CeilingHost(ceiling);
        var running = new List<ClaimedJob>();
        await FillAsync(host, running);
        await (who switch
        {
            Who.Press => InsertAsync(1, "waiter", "{}", waitedSeconds: 1, userId: 7),
            Who.OwnEdit => InsertAsync(1, "waiter", "{}", waitedSeconds: 1, suffix: "-auto"),
            Who.CascadeOfEdit => InsertAsync(1, "waiter", PersonCascade, waitedSeconds: 1, suffix: "-dependents"),
            Who.SystemCascade => InsertAsync(1, "waiter", SystemCascade, waitedSeconds: 31, suffix: "-dependents"),
            _ => InsertAsync(1, "waiter", Started, waitedSeconds: 601),
        });

        // Everybody but a press works on "ceiling - 1" slots (one is kept for a press), on the only one if there is one.
        var slots = Math.Max(1, ceiling - 1);
        Assert.Equal(slots, running.Count);
        var limit = who == Who.Press ? (ceiling == 1 ? 1 : 0) : (older + slots - 1) / slots;

        var months = 0;
        while (!await FillAsync(host, running))
        {
            months++;
            Assert.True(months <= limit, $"{who}, ceiling {ceiling}: still waits after {months} months, limit {limit}");
            foreach (var chain in running)
            {
                await EndMonthAsync(host, chain, next);
            }

            running.Clear();
        }
    }

    /// <summary>
    /// At night: the older jobs are children of a schedule, on two slots, half of them between their steps. A system job behind them
    /// waits one month of each like behind any others; a child itself makes nobody stop.
    /// </summary>
    [Theory]
    [InlineData(Who.SystemCascade)]
    [InlineData(Who.SystemChain)]
    public async Task System_job_behind_nightly_children_waits_one_month_of_each(Who who)
    {
        const string child = """{"year":2026,"nightly":true,"fanOutParentJobId":"night"}""";
        const string startedChild = """{"year":2026,"nightly":true,"fanOutParentJobId":"night","chainAfter":202601}""";
        const int older = 40, slots = 2;
        await InsertAsync(older / 2, "older", startedChild, waitedSeconds: 1300);
        await InsertAsync(older / 2, "older", child, waitedSeconds: 1200);
        await using var host = CeilingHost(slots + 1);
        var running = new List<ClaimedJob>();
        await FillAsync(host, running);
        Assert.Equal(slots, running.Count);
        Assert.True((await host.Queue.TryContinueInPlaceAsync(
            running[0].Claim, startedChild, 202601, Rule, CancellationToken.None)).Continues);

        await (who == Who.SystemCascade
            ? InsertAsync(1, "waiter", SystemCascade, waitedSeconds: 31, suffix: "-dependents")
            : InsertAsync(1, "waiter", Started, waitedSeconds: 601));
        var months = 0;
        while (!await FillAsync(host, running))
        {
            Assert.True(++months <= older / slots, $"{who}: still waits after {months} months");
            foreach (var chain in running)
            {
                await EndMonthAsync(host, chain, startedChild);
            }

            running.Clear();
        }
    }

    /// <summary>
    /// The gain of the change: system chains between their steps do not stop each other every month. After ten minutes one of
    /// them has waited too long and gets its turn (row SystemChain above).
    /// </summary>
    [Fact]
    public async Task Chains_between_their_steps_do_not_stop_each_other()
    {
        await InsertAsync(20, "chain", Started, waitedSeconds: 300);
        await using var host = NewHost();
        var running = await ClaimAsync(host);

        Assert.True((await host.Queue.TryContinueInPlaceAsync(running!.Claim, Started, 202602, Rule, CancellationToken.None)).Continues);
    }

    /// <summary>A person's press gives its slot to another press only: the next claim would hand it straight back to the press.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(8, false)]
    public async Task Press_stops_for_another_press_only(int? waitingUser, bool continues)
    {
        await InsertAsync(1, "press", "{}", waitedSeconds: 5, userId: 7);
        await using var host = NewHost();
        var press = await ClaimAsync(host);
        await InsertAsync(1, "waiter", SystemCascade, waitedSeconds: 1200, suffix: "-dependents", userId: waitingUser);

        Assert.Equal(
            continues,
            (await host.Queue.TryContinueInPlaceAsync(press!.Claim, Started, 202601, Rule, CancellationToken.None)).Continues);
    }

    /// <summary>
    /// fx-recalc-yield-reclaim-gap: two workers, long presses of two people, and other people press all the time. A long press that
    /// gave up its slot gets the next free one, before everybody who came later, although the other long press still runs: a press is
    /// claimed under the whole ceiling, never under the smaller one of system jobs. So it advances one month per other press.
    /// </summary>
    /// <remarks>MUTATIONS: the passes for presses use the ceiling of system jobs - red (nobody is claimed while one press runs); a
    /// press between its steps is not claimed in the pass for presses - red.</remarks>
    [Fact]
    public async Task Long_press_gets_the_next_free_slot_after_the_one_it_gave_way_to()
    {
        const int months = 12;
        await InsertAsync(1, "long", "{}", waitedSeconds: 5, userId: 7);
        await InsertAsync(1, "other-long", "{}", waitedSeconds: 4, userId: 8);
        await using var host = CeilingHost(ceiling: 2);
        var press = await ClaimedAsync(host, "long");
        await ClaimedAsync(host, "other-long");   // keeps its slot to the end of the test

        for (var month = 1; month <= months; month++)
        {
            await InsertAsync(1, "small", "{}", waitedSeconds: 0, userId: 100 + month);
            await Task.Delay(5);   // the rule lets a person wait one millisecond; a slower machine only waits longer
            await EndMonthAsync(host, press, Started);
            var small = await ClaimedAsync(host, "small");
            Assert.Null(await ClaimAsync(host));   // both slots are taken

            // Somebody else presses before the slot is free again: he came later than the long press.
            await InsertAsync(1, "small", "{}", waitedSeconds: 0, userId: 200 + month);
            Assert.True(await host.Queue.CompleteAsync(small.Claim, CancellationToken.None));
            press = await ClaimedAsync(host, "long");

            await EndMonthAsync(host, press, Started);
            small = await ClaimedAsync(host, "small");
            Assert.True(await host.Queue.CompleteAsync(small.Claim, CancellationToken.None));
            press = await ClaimedAsync(host, "long");
        }
    }

    /// <summary>
    /// Two long presses of ONE person do not take both slots from the others: while one runs, people who press later go before the
    /// other. It waits no longer than the running one's month: then that one gives up its slot and stands behind it.
    /// </summary>
    [Fact]
    public async Task Second_long_press_of_a_person_waits_at_most_for_the_month_of_his_first()
    {
        await InsertAsync(1, "long", "{}", waitedSeconds: 5, userId: 7);
        await InsertAsync(1, "own-long", "{}", waitedSeconds: 4, userId: 7);
        await using var host = CeilingHost(ceiling: 2);
        var press = await ClaimedAsync(host, "long");
        var own = await ClaimedAsync(host, "own-long");
        await InsertAsync(1, "small", "{}", waitedSeconds: 0, userId: 101);
        await Task.Delay(5);
        await EndMonthAsync(host, press, Started);
        for (var other = 0; other < 3; other++)
        {
            var small = await ClaimedAsync(host, "small");
            await InsertAsync(1, "small", "{}", waitedSeconds: 0, userId: 102 + other);
            Assert.True(await host.Queue.CompleteAsync(small.Claim, CancellationToken.None));
        }

        await ClaimedAsync(host, "small");
        await EndMonthAsync(host, own, Started);
        await ClaimedAsync(host, "long");
    }

    /// <summary>
    /// Review N2: places kept for interactive work are not taken by cascades of a person's edit - a press starts at once; only the
    /// recalculation after an own edit may use them, as before.
    /// </summary>
    [Fact]
    public async Task Cascades_of_an_edit_leave_the_reserved_places_free()
    {
        await InsertAsync(10, "older", PersonCascade, waitedSeconds: 1200, suffix: "-dependents");
        await using var host = CeilingHost(ceiling: 4, reserved: 2);
        var running = new List<ClaimedJob>();
        await FillAsync(host, running);
        Assert.Equal(2, running.Count);

        await InsertAsync(1, "auto", "{}", waitedSeconds: 1, suffix: "-auto");
        await InsertAsync(1, "waiter", "{}", waitedSeconds: 1, userId: 7);
        Assert.True(await FillAsync(host, running));
        Assert.StartsWith("auto", (await ClaimAsync(host))!.Claim.JobId, StringComparison.Ordinal);
    }

    /// <summary>One month is over: the chain goes on in place or gives up its slot, as <c>RecalculationJob</c> does.</summary>
    private static async Task EndMonthAsync(Host host, ClaimedJob chain, string next)
    {
        var decision = await host.Queue.TryContinueInPlaceAsync(chain.Claim, next, 202601, Rule, CancellationToken.None);
        Assert.False(decision.Continues, "a waiter whose patience has run out must stop every chain after its month");
        Assert.True(await host.Queue.ContinueAsync(chain.Claim, next, TimeSpan.Zero, 202601, CancellationToken.None));
    }

    /// <summary>Claims until the queue gives nothing; <c>true</c> - the waiter got its slot.</summary>
    private static async Task<bool> FillAsync(Host host, List<ClaimedJob> running)
    {
        while (await ClaimAsync(host) is { } job)
        {
            if (job.Claim.JobId.StartsWith("waiter", StringComparison.Ordinal))
            {
                return true;
            }

            running.Add(job);
        }

        return false;
    }

    /// <summary>Claims once: it must be the job with this name.</summary>
    private static async Task<ClaimedJob> ClaimedAsync(Host host, string name)
    {
        var job = await ClaimAsync(host);
        Assert.True(job is not null, $"{name}: nothing was claimed although a slot is free");
        Assert.StartsWith(name + "-", job.Claim.JobId, StringComparison.Ordinal);
        return job;
    }

    private static Task<ClaimedJob?> ClaimAsync(Host host)
        => host.Queue.ClaimAsync([JobLanes.Recalc], "test/order", JobQueueLimits.DefaultLease, CancellationToken.None);

    private Host CeilingHost(int ceiling, int reserved = 0)
    {
        var db = Sql.CreateContext();
        return new Host(
            db, new DbJobQueue(db, new SystemClock(), new QuartzJobTypeLimiter(2, recalcMaxConcurrent: ceiling) { InteractiveReserved = reserved }));
    }

    /// <summary>Queued rows of different documents, the first the oldest.</summary>
    private async Task InsertAsync(
        int count, string name, string payload, int waitedSeconds, string suffix = "", int? userId = null)
    {
        var tag = Guid.NewGuid().ToString("N");
        var ids = string.Create(CultureInfo.InvariantCulture, $"{name}-{tag}-");
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            WITH n AS (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects)
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
                                         TargetKey, Payload, DocumentId, Lane, AvailableAt, ReclaimCount, CreatedByUserId)
            SELECT {ids} + CAST(i AS nvarchar(11)), N'Test.Order', 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(),
                   SYSUTCDATETIME(), SYSUTCDATETIME(),
                   N'Test~' + {ids} + CAST(i AS nvarchar(11)) + {suffix}, {payload},
                   8000000000 + ABS(CAST(CHECKSUM({tag}) AS bigint)) * 1000 + i, {JobLanes.Recalc},
                   DATEADD(millisecond, i - 1, DATEADD(second, -{waitedSeconds}, SYSUTCDATETIME())), 0, {userId}
            FROM n;
            """);
    }
}
