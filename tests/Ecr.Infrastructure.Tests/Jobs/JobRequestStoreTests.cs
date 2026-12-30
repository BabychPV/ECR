using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Who asked for a job (F390): once per person, with the queueing or not at all, gone with the job, passed on with its work.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class JobRequestStoreTests(SqlServerFixture sql, ITestOutputHelper output) : DbJobQueueTestsBase(sql)
{
    private const int Person = 910_001;
    private const int Other = 910_002;

    // The pages and counts are of these two alone: no other test asks for a job in their name.
    private const int Reader = 910_011;
    private const int Colleague = 910_012;

    [Fact]
    public async Task Presses_at_once_leave_one_record_per_person()
    {
        var jobId = await EnqueueAsync();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            await using var host = NewHost();
            await new JobProgressStore(host.Db).MarkAskedAsync(jobId, i % 2 == 0 ? Person : Other, CancellationToken.None);
        }));

        Assert.Equal([Person, Other], await AskedAsync(jobId));
        await using var db = Sql.CreateContext();
        var store = new JobProgressStore(db);
        Assert.True(await store.WasAskedByAsync(jobId, Person, CancellationToken.None));
        Assert.False(await store.WasAskedByAsync(jobId, Person + 7, CancellationToken.None));

        // A job that has gone in the meantime is no failure of the press.
        await store.MarkAskedAsync("no-such-job", Person, CancellationToken.None);
        Assert.Empty(await AskedAsync("no-such-job"));
    }

    [Fact]
    public async Task The_record_goes_back_with_the_transaction_of_the_queueing()
    {
        await using var host = NewHost();
        var store = new JobProgressStore(host.Db);
        var target = Target();
        string queued;
        await using (var tx = await host.Db.Database.BeginTransactionAsync())
        {
            queued = (await host.Queue.EnqueueAsync(Request(target), CancellationToken.None)).JobId;
            await store.MarkAskedAsync(queued, Person, CancellationToken.None);
            await tx.RollbackAsync();
        }

        Assert.Null(await RowAsync(queued));
        Assert.Empty(await AskedAsync(queued));
    }

    [Fact]
    public async Task Work_taken_over_by_the_job_behind_takes_its_requests_along()
    {
        var target = Target();
        var first = await EnqueueAsync(target);
        await using var worker = NewHost();
        var store = new JobProgressStore(worker.Db);
        await store.MarkAskedAsync(first, Person, CancellationToken.None);
        await store.MarkAskedAsync(first, Other, CancellationToken.None);
        var claim = (await worker.ClaimAsync())!.Claim;
        var behind = await EnqueueAsync(target);
        await store.MarkAskedAsync(behind, Other, CancellationToken.None);
        Assert.NotEqual(first, behind);

        Assert.True(await worker.Queue.RequeueAsync(claim, TimeSpan.Zero, CancellationToken.None));

        Assert.Equal("Cancelled", (await RowAsync(first))!.State);
        Assert.Equal([Person, Other], await AskedAsync(behind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_superseded_job_hands_its_requests_to_the_new_one_through_a_chain(bool batch)
    {
        var target = Target();
        await using var worker = NewHost();
        var store = new JobProgressStore(worker.Db);
        var superseding = Request(target) with { SupersedeRunning = true };
        async Task<string> SupersedeAsync()
            => (batch
                ? (await worker.Queue.EnqueueManyAsync([superseding], CancellationToken.None))[0]
                : await worker.Queue.EnqueueAsync(superseding, CancellationToken.None)).JobId;

        // One person asks, another joins, and the job runs.
        var first = await EnqueueAsync(target);
        await store.MarkAskedAsync(first, Person, CancellationToken.None);
        Assert.Equal(first, await EnqueueAsync(target));
        await store.MarkAskedAsync(first, Other, CancellationToken.None);
        var claim = (await worker.ClaimAsync())!.Claim;

        var second = await SupersedeAsync();
        Assert.NotEqual(first, second);
        Assert.Equal([Person, Other], await AskedAsync(second));

        // Again while the second one waits: it stays, and nobody is there twice.
        Assert.Equal(second, await SupersedeAsync());
        Assert.Equal([Person, Other], await AskedAsync(second));
        await store.MarkAskedAsync(second, Person + 2, CancellationToken.None);

        Assert.True(await worker.Queue.AcknowledgeCancelAsync(claim, CancellationToken.None));
        Assert.Equal(second, (await worker.ClaimAsync())!.Claim.JobId);
        var third = await SupersedeAsync();
        Assert.NotEqual(second, third);
        Assert.Equal([Person, Other, Person + 2], await AskedAsync(third));
    }

    [Fact]
    public async Task Requests_of_a_superseded_job_go_back_with_the_transaction()
    {
        var target = Target();
        var first = await EnqueueAsync(target);
        await using var host = NewHost();
        await new JobProgressStore(host.Db).MarkAskedAsync(first, Person, CancellationToken.None);
        await host.ClaimAsync();
        string second;
        await using (var tx = await host.Db.Database.BeginTransactionAsync())
        {
            second = (await host.Queue.EnqueueAsync(Request(target) with { SupersedeRunning = true }, CancellationToken.None)).JobId;
            await tx.RollbackAsync();
        }

        Assert.Empty(await AskedAsync(second));
        Assert.Equal([Person], await AskedAsync(first));
        Assert.False(await host.Queue.IsCancelRequestedAsync(first, CancellationToken.None));
    }

    [Fact]
    public async Task Requests_are_passed_on_by_a_job_that_runs_or_is_cancelled_and_not_by_one_that_has_ended()
    {
        var at = DateTime.UtcNow;
        var ids = new Dictionary<string, string>();
        await using var db = Sql.CreateContext();
        foreach (var state in new[] { "Running", "Cancelled", "Failed", "Succeeded" })
        {
            var job = new JobProgress(ids[state] = $"{state}-{Guid.NewGuid():N}", Code, at, null);
            if (state != "Running")
            {
                job.Finish(state, null, at);
            }

            db.JobProgresses.Add(job);
        }

        await db.SaveChangesAsync();
        var store = new JobProgressStore(db);
        var person = Person;
        foreach (var id in ids.Values)
        {
            await store.MarkAskedAsync(id, person++, CancellationToken.None);
        }

        var next = await EnqueueAsync();
        await store.PassRequestsOnAsync([.. ids.Values], next, CancellationToken.None);
        await store.PassRequestsOnAsync([.. ids.Values], next, CancellationToken.None);
        Assert.Equal([Person, Person + 1], await AskedAsync(next));

        // These four are in no lane, so the clean-up of the queue tests leaves them.
        var rows = ids.Values.ToList();
        await db.JobRequests.Where(r => rows.Contains(r.JobId)).ExecuteDeleteAsync();
        await db.JobProgresses.Where(p => rows.Contains(p.JobId)).ExecuteDeleteAsync();
    }

    /// <summary>M3: a poll of "My tasks" reads as much for 100 000 jobs of a person as for 1 000.</summary>
    [Fact]
    public async Task A_poll_does_not_read_all_jobs_of_the_person()
    {
        var formula = typeof(IFormulaRecalculationJob).FullName!;
        var drawer = new JobListFilter(CreatedByUserId: Reader, HideRoutine: true, HideChildren: true);
        var mine = new JobListFilter(CreatedByUserId: Reader);
        await using var db = Sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        var store = new JobProgressStore(db);
        try
        {
            var from = 0;
            foreach (var to in new[] { 1_000, 100_000 })
            {
                // One in 100 was asked for, one in 1 000 failed, one in ten of those asked for is of another person; the rest are saves.
                await db.Database.ExecuteSqlAsync($"""
                    WITH n AS (SELECT TOP ({to}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                    INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, CreatedByUserId, Payload)
                    SELECT CONCAT(N'pages-of-poll-', i), IIF(i % 5 = 0, {Code}, {formula}), IIF(i % 1000 = 7, N'Failed', N'Succeeded'), 100, t.At, t.At, t.At, t.At,
                           IIF(i % 1000 = 0, {Colleague}, {Reader}), CONCAT(N'{"{"}"documentId":', i, N'{"}"}')
                      FROM n CROSS APPLY (SELECT DATEADD(SECOND, i * 26, CAST('2026-11-01' AS datetime2(3))) AS At) AS t
                     WHERE i > {from};
                    """);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
                    SELECT {Reader}, p.JobId, p.StartedAt FROM itg.JobProgress AS p
                     WHERE p.JobId LIKE N'pages-of-poll-%00' AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS r WHERE r.JobId = p.JobId);
                    """);
                await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress; UPDATE STATISTICS itg.JobRequest;");
                from = to;

                var now = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(26.0 * to);
                var pollBefore = await CostAsync(db, () => BeforeAsync(db, formula));
                var allBefore = await CostAsync(db, () => BeforeAsync(db, "none"));
                var sumBefore = await CostAsync(db, () => SummaryBeforeAsync(db, now));
                var poll = await CostAsync(db, () => store.ListRecentAsync(drawer, 51, CancellationToken.None));
                var all = await CostAsync(db, () => store.ListRecentAsync(mine, 51, CancellationToken.None));
                var count = await CostAsync(db, () => store.CountAsync(drawer, CancellationToken.None));
                var sum = await CostAsync(db, () => store.SummarizeAsync(Reader, now, CancellationToken.None));
                var text = $"{to} jobs, (pages of a call, CPU ms of 20): poll {pollBefore} -> {poll}; mine {allBefore} -> {all}; "
                    + $"summary {sumBefore} -> {sum}; count {count}";
                output.WriteLine(text);
                Assert.True(poll.Pages <= 1_500 && all.Pages <= 1_500 && sum.Pages <= sumBefore.Pages + 1_500, text);

                var shown = await store.ListRecentAsync(drawer, 51, CancellationToken.None);
                Assert.Equal(to == 1_000 ? 11 : 51, shown.Count);
                Assert.Equal(shown.OrderByDescending(j => j.UpdatedAt).Select(j => j.JobId), shown.Select(j => j.JobId));
                Assert.Contains(shown, j => j.State == "Failed");
                Assert.Contains(shown, j => j.CreatedByUserId == Colleague);
                Assert.Equal((to / 100) + (to / 1_000), await store.CountAsync(drawer, CancellationToken.None));
                Assert.Equal(to, await store.CountAsync(mine, CancellationToken.None));
            }
        }
        finally
        {
            await db.JobRequests.Where(r => r.JobId.StartsWith("pages-of-poll-")).ExecuteDeleteAsync();
            await db.JobProgresses.Where(p => p.JobId.StartsWith("pages-of-poll-")).ExecuteDeleteAsync();
        }
    }

    /// <summary>The page as it was read before F390: queued in the name of the person, without successful formula jobs.</summary>
    private static Task<List<string>> BeforeAsync(EcrDbContext db, string formula)
        => db.JobProgresses.AsNoTracking()
            .Where(p => p.CreatedByUserId == Reader && !(p.JobCode == formula && p.State == "Succeeded") && p.FanOutParentJobId == null)
            .OrderByDescending(p => p.UpdatedAt).ThenBy(p => p.JobId).Take(51)
            .Select(p => p.JobId + p.Message + p.ErrorCode + p.TargetKey + p.CorrelationId).ToListAsync();

    /// <summary>The counters as they were read before F390: the jobs queued in the name of the person.</summary>
    private static async Task<int> SummaryBeforeAsync(EcrDbContext db, DateTime now)
    {
        var since = now.AddHours(-24);
        var own = db.JobProgresses.AsNoTracking().Where(p => p.CreatedByUserId == Reader);
        var counts = await own
            .Where(p => p.State == "Running" || p.State == "Queued" || ((p.State == "Failed" || p.State == "Succeeded") && p.UpdatedAt >= since))
            .GroupBy(p => p.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        await own
            .Where(p => p.UpdatedAt >= since && p.CreatedAt != null && (p.Attempt == null || p.Attempt == 1)
                        && (p.State == "Running" || p.State == "Succeeded" || p.State == "Failed"))
            .Select(p => (double?)EF.Functions.DateDiffMillisecond(p.CreatedAt!.Value, p.StartedAt)).AverageAsync();
        return counts.Count;
    }

    private static async Task<(long Pages, int CpuMs)> CostAsync<T>(EcrDbContext db, Func<Task<T>> call)
    {
        var (pages, _) = await PagesOf.SmallestAsync(db, call);
        await db.Database.OpenConnectionAsync();
        try
        {
            var start = await CpuAsync(db);
            for (var i = 0; i < 20; i++)
            {
                await call();
            }

            return (pages, await CpuAsync(db) - start);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static Task<int> CpuAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<int>("SELECT cpu_time AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    [Fact]
    public async Task The_daily_clean_up_leaves_what_was_asked_for_and_the_monthly_one_takes_both()
    {
        var at = new DateTime(2002, 8, 1, 9, 0, 0, DateTimeKind.Utc);
        var formula = typeof(IFormulaRecalculationJob).FullName!;
        var asked = $"asked-{Guid.NewGuid():N}";
        var routine = $"routine-{Guid.NewGuid():N}";
        await using var db = Sql.CreateContext();
        foreach (var id in new[] { asked, routine })
        {
            var job = new JobProgress(id, formula, at, Person);
            job.Finish("Succeeded", null, at);
            db.JobProgresses.Add(job);
        }

        await db.SaveChangesAsync();
        var store = new JobProgressStore(db);
        await store.MarkAskedAsync(asked, Person, CancellationToken.None);
        await db.JobRequests.Where(r => r.JobId == asked).ExecuteUpdateAsync(s => s.SetProperty(r => r.RequestedAt, at));

        await store.PurgeRoutineSucceededAsync(at.AddDays(1), 100_000, CancellationToken.None);
        Assert.NotNull(await RowAsync(asked));
        Assert.Null(await RowAsync(routine));

        await store.PurgeFinishedAsync(at.AddDays(1), 100_000, CancellationToken.None);
        Assert.Null(await RowAsync(asked));
        Assert.Empty(await AskedAsync(asked));
    }

    private async Task<List<int>> AskedAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        return await db.JobRequests.AsNoTracking().Where(r => r.JobId == jobId).Select(r => r.UserId).OrderBy(u => u).ToListAsync();
    }
}
