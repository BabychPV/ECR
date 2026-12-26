// tests/Ecr.Infrastructure.Tests/Jobs/JobErrorDetailsTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// H13: the whole reason of a failed job (<c>itg.JobProgress.ErrorDetails</c>). It may be long, so a list of jobs and a poll of a state never
/// read it; it belongs to one failure, so a restart takes it away.
/// </summary>
/// <remarks>
/// Mutations: <c>ErrorDetails = NULL</c> taken out of the restart of the queue, <c>ErrorDetails = null</c> out of <c>JobProgress.Queue</c>;
/// <c>p.ErrorDetails</c> added to the projection of <c>FindAsync</c> or <c>ListRecentAsync</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "H13")]
public sealed class JobErrorDetailsTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const string Column = "ErrorDetails";

    [Fact]
    public async Task The_queue_keeps_the_longest_reason_whole_until_the_job_is_restarted()
    {
        var whole = new string('a', IJobProgressStore.MaxErrorDetailsLength - 1) + "z";
        var jobId = await EnqueueAsync();
        await using var host = NewHost();
        var claim = (await host.ClaimAsync())!.Claim;

        Assert.True(await host.Queue.FailAsync(claim, "short", "ECR-SYS-0500", CancellationToken.None, whole));
        Assert.Equal(whole, await DetailsAsync(jobId));

        Assert.Equal(JobRestartOutcome.Restarted, await host.Queue.RestartAsync(jobId, CancellationToken.None));
        Assert.Null(await DetailsAsync(jobId));
    }

    [Fact]
    public async Task The_mirror_of_the_queue_in_memory_keeps_it_until_the_job_is_queued_again()
    {
        var jobId = $"jed-{Guid.NewGuid():N}";
        var at = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        try
        {
            await using var db = Sql.CreateContext();
            var store = new JobProgressStore(db);
            await store.StartAsync(jobId, Code, at, CancellationToken.None);
            await store.FinishAsync(jobId, "Failed", "short", at.AddSeconds(5), CancellationToken.None, "ECR-SYS-0500", "the whole reason");
            Assert.Equal("the whole reason", await DetailsAsync(jobId));

            Assert.True(await store.RestartAsync(jobId, at.AddMinutes(1), CancellationToken.None));
            Assert.Null(await DetailsAsync(jobId));
        }
        finally
        {
            await using var db = Sql.CreateContext();
            await db.JobRunHistory.Where(h => h.JobId == jobId).ExecuteDeleteAsync();
            await db.JobProgresses.Where(p => p.JobId == jobId).ExecuteDeleteAsync();
        }
    }

    /// <summary>The columns every polled question reads, as they go to the server. The last question proves that the column would be seen.</summary>
    [Fact]
    public async Task Lists_and_polled_states_do_not_read_it()
    {
        var jobId = await EnqueueAsync();
        await using (var host = NewHost())
        {
            Assert.True(await host.Queue.FailAsync((await host.ClaimAsync())!.Claim, "short", null, CancellationToken.None, "whole"));
        }

        var recorder = new Recorder();
        await using var db = Sql.CreateContext(recorder);
        var store = new JobProgressStore(db);
        var since = DateTime.UtcNow.AddDays(-1);

        Assert.Equal("short", (await store.FindAsync(jobId, CancellationToken.None))?.Error);
        Assert.Contains(await store.ListRecentAsync(new JobListFilter(State: "Failed", JobCode: Code), 50, CancellationToken.None), j => j.JobId == jobId);
        Assert.True(await store.CountAsync(new JobListFilter(State: "Failed", JobCode: Code), CancellationToken.None) > 0);
        await store.SummarizeAsync(null, DateTime.UtcNow, CancellationToken.None);
        var state = new DocumentCalcStatusStore(db);
        await state.ActiveAsync(1, CancellationToken.None);
        await state.LastFailuresAsync(1, since, CancellationToken.None);
        await state.LastFailuresOfYearAsync(1, 1, 2026, since, CancellationToken.None);

        Assert.True(recorder.Texts.Count >= 7, $"{recorder.Texts.Count} commands seen");
        Assert.DoesNotContain(recorder.Texts, t => t.Contains(Column, StringComparison.Ordinal));

        Assert.Equal("whole", await store.GetErrorDetailsAsync(jobId, CancellationToken.None));
        Assert.Contains(Column, recorder.Texts[^1], StringComparison.Ordinal);
    }

    private async Task<string?> DetailsAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        return await new JobProgressStore(db).GetErrorDetailsAsync(jobId, CancellationToken.None);
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
