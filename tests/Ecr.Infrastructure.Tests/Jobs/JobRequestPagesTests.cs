using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What "My tasks" costs a person with many jobs (F390).</summary>
/// <remarks>The database is of this class alone, so nothing is deleted at the end. With the index of the failed or of the active jobs not named in <see cref="JobProgressStore"/> the pages grow with the jobs, and it is red.</remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class JobRequestPagesTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    private const string Code = "Ecr.Test.JobRequestPages";
    private const int Reader = 910_011;
    private const int Colleague = 910_012;

    /// <summary>M3: a poll of "My tasks" reads as much for 100 000 jobs of a person as for 1 000.</summary>
    [Fact]
    public async Task A_poll_does_not_read_all_jobs_of_the_person()
    {
        var formula = typeof(IFormulaRecalculationJob).FullName!;
        var drawer = new JobListFilter(CreatedByUserId: Reader, HideRoutine: true, HideChildren: true);
        var mine = new JobListFilter(CreatedByUserId: Reader);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        var store = new JobProgressStore(db);
        // One waits in the queue of the database, one runs outside it: they are read from two indexes.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, CreatedByUserId, Lane, AvailableAt)
            SELECT v.Id, {Code}, v.St, 0, v.At, v.At, v.At, v.At, {Reader}, v.Lane, IIF(v.Lane IS NULL, NULL, v.At)
              FROM (VALUES (N'pages-of-poll-queued', N'Queued', 'default', CAST('2027-03-01' AS datetime2(3))),
                           (N'pages-of-poll-outside', N'Running', NULL, CAST('2027-03-02' AS datetime2(3)))) AS v (Id, St, Lane, At);
            """);
        var there = 0;
        foreach (var to in new[] { 1_000, 100_000 })
        {
            // One in 100 was asked for, one in 1 000 failed, one in ten of those asked for is of another person; the rest are saves.
            while (there < to)
            {
                // In portions, so that the log of the test database stays small.
                var last = Math.Min(to, there + 10_000);
                await db.Database.ExecuteSqlAsync($"""
                    WITH n AS (SELECT TOP ({last}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                    INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, CreatedByUserId, Payload)
                    SELECT CONCAT(N'pages-of-poll-', i), IIF(i % 5 = 0, {Code}, {formula}), IIF(i % 1000 = 7, N'Failed', N'Succeeded'), 100, t.At, t.At, t.At, t.At,
                           IIF(i % 1000 = 0, {Colleague}, {Reader}), CONCAT(N'{"{"}"documentId":', i, N'{"}"}')
                      FROM n CROSS APPLY (SELECT DATEADD(SECOND, i * 26, CAST('2026-11-01' AS datetime2(3))) AS At) AS t
                     WHERE i > {there};
                    """);
                await db.Database.ExecuteSqlRawAsync("CHECKPOINT;");
                there = last;
            }

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
                SELECT {Reader}, p.JobId, p.StartedAt FROM itg.JobProgress AS p
                 WHERE p.JobId LIKE N'pages-of-poll-%00' AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS r WHERE r.JobId = p.JobId);
                """);
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress; UPDATE STATISTICS itg.JobRequest;");

            var now = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(26.0 * to);
            var pollBefore = await CostAsync(db, () => BeforeAsync(db, formula));
            var allBefore = await CostAsync(db, () => BeforeAsync(db, "none"));
            var sumBefore = await CostAsync(db, () => SummaryBeforeAsync(db, now));
            var poll = await CostAsync(db, () => store.ListRecentAsync(drawer, 51, CancellationToken.None));
            var all = await CostAsync(db, () => store.ListRecentAsync(mine, 51, CancellationToken.None));
            var count = await CostAsync(db, () => store.CountAsync(drawer, CancellationToken.None));
            var countMine = await CostAsync(db, () => store.CountAsync(mine, CancellationToken.None));
            var sum = await CostAsync(db, () => store.SummarizeAsync(Reader, now, CancellationToken.None));
            var text = $"{to} jobs, (pages of a call, CPU ms of 20): poll {pollBefore} -> {poll}; mine {allBefore} -> {all}; "
                + $"summary {sumBefore} -> {sum}; count {count}; count of mine {countMine}";
            output.WriteLine(text);
            Assert.True(poll.Pages <= 1_500 && all.Pages <= 1_500 && sum.Pages <= sumBefore.Pages + 1_500, text);

            var shown = await store.ListRecentAsync(drawer, 51, CancellationToken.None);
            Assert.Equal(to == 1_000 ? 13 : 51, shown.Count);
            Assert.Equal(["pages-of-poll-outside", "pages-of-poll-queued"], shown.Take(2).Select(j => j.JobId));
            Assert.Equal(shown.OrderByDescending(j => j.UpdatedAt).Select(j => j.JobId), shown.Select(j => j.JobId));
            Assert.Contains(shown, j => j.State == "Failed");
            var counters = await store.SummarizeAsync(Reader, now, CancellationToken.None);
            Assert.Equal((1, 1), (counters.Running, counters.Queued));
            Assert.Contains(shown, j => j.CreatedByUserId == Colleague);
            Assert.Equal((to / 100) + (to / 1_000) + 2, await store.CountAsync(drawer, CancellationToken.None));
            Assert.Equal(to + 2, await store.CountAsync(mine, CancellationToken.None));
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
}
