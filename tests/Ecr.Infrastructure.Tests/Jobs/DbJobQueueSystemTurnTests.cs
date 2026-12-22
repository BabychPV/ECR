// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueSystemTurnTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-queue, review M1/M2: who gets the slot a chain leaves between two months. A cascade that a person's edit caused -
/// at once; a system job that has waited 30 s and has not started yet - before any chain goes on, one after another. A new
/// cascade behind 200 older chains must not wait longer than it did before the chains ran several months in one claim.
/// </summary>
/// <remarks>
/// Real queue, one slot, one "month" per loop turn; the waiting times are written into the rows, nothing is slept.
/// MUTATIONS: the claim without the "waited, not started" pass - red (started chains go first); a chain counts as such a waiter -
/// red (chains stop each other every month); no limit for a chain that itself waits too long - red (its row); the claim does not
/// know a person's cascade - red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DbJobQueueSystemTurnTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const int Chains = 200;

    private const string Started = """{"year":2026,"chainAfter":202601}""";

    private const string NotStarted = """{"year":2026}""";

    private static readonly QueueYieldRule Rule = new(TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(30));

    /// <summary>
    /// 200 chains older than the cascade, one of them running. If all have started, the cascade gets the next slot. If none has
    /// (they wait too, and longer), each takes one month before it - as before this change, not a full 30 s turn each.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, Chains)]
    public async Task New_cascade_behind_200_older_chains_waits_months_not_turns(bool started, int maxMonths)
    {
        await InsertAsync(Chains, "chain", started ? Started : NotStarted, waitedSeconds: 300);
        await using var host = NewHost();
        var running = await ClaimAsync(host);
        Assert.NotNull(running);
        await InsertAsync(1, "cascade", """{"cascadePeriods":[202603]}""", waitedSeconds: 60, suffix: "-dependents");

        var months = 0;
        while (!running!.Claim.JobId.StartsWith("cascade", StringComparison.Ordinal))
        {
            months++;
            Assert.True(months <= maxMonths, $"the cascade still waits after {months} months of older chains");
            var decision = await host.Queue.TryContinueInPlaceAsync(running.Claim, Started, 202601, Rule, CancellationToken.None);
            Assert.Equal("system", decision.Reason);
            Assert.True(await host.Queue.ContinueAsync(running.Claim, Started, TimeSpan.Zero, 202601, CancellationToken.None));
            running = await ClaimAsync(host);
        }

        // Nobody new waits any more: the chains run on in place, they do not stop each other every month.
        Assert.True(await host.Queue.CompleteAsync(running.Claim, CancellationToken.None));
        var chain = await ClaimAsync(host);
        Assert.StartsWith("chain", chain!.Claim.JobId, StringComparison.Ordinal);
        Assert.True((await host.Queue.TryContinueInPlaceAsync(chain.Claim, Started, 202602, Rule, CancellationToken.None)).Continues);
    }

    /// <summary>Several cascades are taken one after another, oldest first, before any chain goes on.</summary>
    [Fact]
    public async Task Waiting_cascades_go_one_after_another_before_a_chain()
    {
        await InsertAsync(5, "chain", Started, waitedSeconds: 300);
        for (var i = 1; i <= 3; i++)
        {
            await InsertAsync(1, $"cascade{i}", """{"cascadePeriods":[202603]}""", waitedSeconds: 100 - (i * 10), suffix: "-dependents");
        }

        await using var host = NewHost();
        var order = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var job = await ClaimAsync(host);
            order.Add(job!.Claim.JobId.Split('-')[0]);
            Assert.True(await host.Queue.CompleteAsync(job.Claim, CancellationToken.None));
        }

        Assert.Equal(["cascade1", "cascade2", "cascade3", "chain"], order);
    }

    /// <summary>A system job that has waited less than 30 s has no priority: the older chain goes on.</summary>
    [Fact]
    public async Task Young_system_job_stays_in_line()
    {
        await InsertAsync(1, "chain", Started, waitedSeconds: 300);
        await InsertAsync(1, "cascade", """{"cascadePeriods":[202603]}""", waitedSeconds: 10, suffix: "-dependents");
        await using var host = NewHost();

        Assert.StartsWith("chain", (await ClaimAsync(host))!.Claim.JobId, StringComparison.Ordinal);
    }

    /// <summary>A steady stream of new system jobs does not stop a started chain for good: after a long wait it has its turn.</summary>
    [Fact]
    public async Task Chain_that_has_waited_long_itself_goes_before_new_system_jobs()
    {
        await InsertAsync(1, "chain", Started, waitedSeconds: 3600, touchedSeconds: 3600);
        await InsertAsync(3, "cascade", """{"cascadePeriods":[202603]}""", waitedSeconds: 60, suffix: "-dependents");
        await using var host = NewHost();

        Assert.StartsWith("chain", (await ClaimAsync(host))!.Claim.JobId, StringComparison.Ordinal);
    }

    /// <summary>
    /// The chain yields at once to a cascade caused by a person's edit, and the claim gives the slot to it: not to the older
    /// system jobs, which would yield it again month after month.
    /// </summary>
    [Fact]
    public async Task Cascade_of_a_person_s_edit_gets_the_slot_the_chain_left()
    {
        await InsertAsync(20, "chain", NotStarted, waitedSeconds: 300);
        await using var host = NewHost();
        var running = await ClaimAsync(host);
        await InsertAsync(1, "person", """{"cascadePeriods":[202603],"personEdit":true}""", waitedSeconds: 1, suffix: "-dependents");

        var decision = await host.Queue.TryContinueInPlaceAsync(running!.Claim, Started, 202601, Rule, CancellationToken.None);
        Assert.False(decision.Continues);
        Assert.True(await host.Queue.ContinueAsync(running.Claim, Started, TimeSpan.Zero, 202601, CancellationToken.None));

        Assert.StartsWith("person", (await ClaimAsync(host))!.Claim.JobId, StringComparison.Ordinal);
    }

    private static Task<ClaimedJob?> ClaimAsync(Host host)
        => host.Queue.ClaimAsync([JobLanes.Recalc], "test/turn", JobQueueLimits.DefaultLease, CancellationToken.None);

    /// <summary>Queued system rows of different documents, the first the oldest; the row was last touched <paramref name="touchedSeconds"/> ago.</summary>
    private async Task InsertAsync(
        int count, string name, string payload, int waitedSeconds, string suffix = "", int touchedSeconds = 0)
    {
        var tag = Guid.NewGuid().ToString("N");
        var ids = string.Create(CultureInfo.InvariantCulture, $"{name}-{tag}-");
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            WITH n AS (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects)
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
                                         TargetKey, Payload, DocumentId, Lane, AvailableAt, ReclaimCount)
            SELECT {ids} + CAST(i AS nvarchar(11)), N'Test.Turn', 'Queued', 0, SYSUTCDATETIME(),
                   DATEADD(second, -{touchedSeconds}, SYSUTCDATETIME()), SYSUTCDATETIME(), SYSUTCDATETIME(),
                   N'Test~' + {ids} + CAST(i AS nvarchar(11)) + {suffix}, {payload},
                   8000000000 + ABS(CAST(CHECKSUM({tag}) AS bigint)) * 1000 + i, {JobLanes.Recalc},
                   DATEADD(millisecond, i - 1, DATEADD(second, -{waitedSeconds}, SYSUTCDATETIME())), 0
            FROM n;
            """);
    }
}
