using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The average start delay on the page of all jobs is read once a minute for everyone; the counters beside it are exact (F390).</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class JobStartDelayCacheTests(SqlServerFixture sql)
{
    private const int Person = 910_021;
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_second_who_asks_reads_the_counters_only_and_they_are_exact()
    {
        var kept = new JobStartDelayCache();
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        async Task<(int Commands, int Queued)> AskAsync(int? author, DateTime now)
        {
            counter.Tally.Reset();
            var summary = await new JobProgressStore(db, kept).SummarizeAsync(author, now, CancellationToken.None);
            return (counter.Tally.Snapshot().Total, summary.Queued);
        }

        var first = await AskAsync(null, Now);
        Assert.Equal(2, first.Commands);

        var id = $"delay-{Guid.NewGuid():N}";
        var job = new JobProgress(id, "Ecr.Test.JobStartDelay", Now, Person);
        job.Queue(Now);
        db.JobProgresses.Add(job);
        await db.SaveChangesAsync();
        try
        {
            Assert.Equal((1, first.Queued + 1), await AskAsync(null, Now.AddSeconds(59)));
            Assert.Equal(2, (await AskAsync(null, Now.AddSeconds(60))).Commands);

            // The number of a person is of their own jobs: neither taken from the shared one nor left in it.
            Assert.Equal((2, 1), await AskAsync(Person, Now.AddSeconds(61)));
            Assert.Equal((2, 0), await AskAsync(Person + 1, Now.AddSeconds(61)));
        }
        finally
        {
            await db.JobProgresses.Where(p => p.JobId == id).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Many_at_once_make_one_search_and_a_failed_one_is_not_kept()
    {
        var kept = new JobStartDelayCache();
        await Assert.ThrowsAsync<TimeoutException>(() => kept.GetAsync(Now, _ => throw new TimeoutException(), CancellationToken.None));

        var searches = 0;
        var gate = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = Enumerable.Range(0, 16)
            .Select(i => kept.GetAsync(
                Now.AddSeconds(i % 3),
                _ =>
                {
                    Interlocked.Increment(ref searches);
                    return gate.Task;
                },
                CancellationToken.None))
            .ToList();
        gate.SetResult(1_500);

        Assert.All(await Task.WhenAll(asking), value => Assert.Equal(1_500, value));
        Assert.Equal(1, searches);
    }
}
