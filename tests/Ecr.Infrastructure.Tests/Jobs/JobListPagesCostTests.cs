using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// What the job list costs with 100,000 failed jobs: the total, the newest page and the twentieth one, in logical reads.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
public sealed class JobListPagesCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int Jobs = 100_000;

    private const int Portion = 10_000;

    /// <summary>A count reads every matching entry of the index, not more: under a tenth of a page per job.</summary>
    private const long CountCeiling = Jobs / 10;

    /// <summary>A page of 50 jobs: a seek and at most a few pages per job shown.</summary>
    private const long PageCeiling = 500;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_twentieth_page_of_failed_jobs_costs_what_the_first_one_does()
    {
        var code = $"cost-{Guid.NewGuid():N}"[..30];
        var newest = DateTime.UtcNow.AddDays(-40);

        await using (var db = sql.CreateContext())
        {
            db.Database.SetCommandTimeout(300);
            // Three jobs of each moment: the order inside a moment is part of the place a page goes on from.
            // In portions with a checkpoint: one statement for all of them grows the log over the ceiling of the test database.
            for (var from = 0; from < Jobs; from += Portion)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT INTO itg.JobProgress (JobId, JobCode, State, StartedAt, UpdatedAt, CreatedAt)
                     SELECT CONCAT({code}, N'-', RIGHT(CONCAT(N'000000', n.N), 6)), {code}, N'Failed',
                            DATEADD(second, -(n.N / 3), CONVERT(datetime2(3), {newest})),
                            DATEADD(second, -(n.N / 3), CONVERT(datetime2(3), {newest})),
                            DATEADD(second, -(n.N / 3), CONVERT(datetime2(3), {newest}))
                       FROM (SELECT TOP ({Portion}) {from} + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                               FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
                     CHECKPOINT;
                     """);
            }

            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress WITH FULLSCAN");
        }

        try
        {
            var filter = new JobListFilter(State: "Failed");

            var (total, count) = await ReadsAsync(store => store.CountAsync(filter, default));
            var (first, page1) = await ReadsAsync(store => store.ListRecentAsync(filter, 50, default));

            // The twentieth page goes on from the 950th job.
            JobListCursor last;
            string[] expected;
            await using (var db = sql.CreateContext())
            {
                var ordered = db.JobProgresses.AsNoTracking()
                    .Where(p => p.State == "Failed")
                    .OrderByDescending(p => p.UpdatedAt)
                    .ThenByDescending(p => p.JobId);
                var at = await ordered.Skip(949).Select(p => new { p.UpdatedAt, p.JobId }).FirstAsync();
                last = new JobListCursor(at.UpdatedAt, at.JobId);
                expected = await ordered.Skip(950).Take(50).Select(p => p.JobId).ToArrayAsync();
            }

            var (deep, page20) = await ReadsAsync(store => store.ListRecentAsync(filter with { Before = last }, 50, default));

            var measured = string.Create(
                CultureInfo.InvariantCulture, $"logical reads with {total} failed jobs: count {count}, page 1 {page1}, page 20 {page20}");
            output.WriteLine(measured);
            Console.WriteLine(measured);

            Assert.True(total >= Jobs, measured);
            Assert.Equal(50, first.Count);
            Assert.Equal(expected, deep.Select(j => j.JobId).ToArray());
            Assert.True(count <= CountCeiling && page1 <= PageCeiling && page20 <= PageCeiling, measured);
        }
        finally
        {
            await using var db = sql.CreateContext();
            db.Database.SetCommandTimeout(300);
            for (var from = 0; from < Jobs; from += Portion)
            {
                await db.Database.ExecuteSqlAsync(
                    $"DELETE TOP ({Portion}) FROM itg.JobProgress WHERE JobCode = {code}; CHECKPOINT;");
            }
        }
    }

    /// <summary>The result of a call of the store and the logical reads the session spent on it.</summary>
    private async Task<(T Result, long Reads)> ReadsAsync<T>(Func<JobProgressStore, Task<T>> call)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.OpenConnectionAsync();

        // The counter of the session, not the messages of STATISTICS IO: those are lost when a reader is closed.
        async Task<long> SoFarAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();

        // The first call pays for the compilation of the plan, the second one is the price of a page.
        await call(new JobProgressStore(db));

        var before = await SoFarAsync();
        var result = await call(new JobProgressStore(db));

        return (result, await SoFarAsync() - before);
    }
}
