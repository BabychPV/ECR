using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Quartz;
using Quartz.Impl.Matchers;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>Two servers, a job that has failed for good, and one that nobody wants any more (F372).</content>
public sealed partial class QuartzJobProcessEndTests
{
    /// <summary>The row of a job of another server is closed after five minutes of silence, but that server may still run the job.</summary>
    [Fact]
    public async Task A_job_of_another_server_is_queued_only_after_a_long_silence()
    {
        var id = $"{nameof(IRowWindowFetchJob)}~t{Guid.NewGuid():N}~{Guid.NewGuid():N}";
        await using var db = Context();
        var store = new QuartzDelayedJobStore(db);
        await new JobProgressStore(db).QueueAsync(id, Code, DateTime.UtcNow, CancellationToken.None);
        await store.SaveAsync(id, Code, "{}", DateTime.UtcNow, null, DateTime.UtcNow, CancellationToken.None);
        await ClosedByTheStartAsync(id);
        var here = await ProcessAsync();

        await SilentAsync("other-server/api/1", TimeSpan.FromMinutes(29));
        Assert.Equal(0, await here.RecoverAsync());
        Assert.Equal([id], await StoredAsync());
        Assert.Empty(await store.OrphansAsync(DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(1, store.LeftForLater);

        await SilentAsync("other-server/api/1", TimeSpan.FromMinutes(31));
        Assert.Single(await store.OrphansAsync(DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(0, store.LeftForLater);

        // An earlier process of this server is gone for certain.
        await SilentAsync(
            JobProgressStore.InstanceIdOf(JobProgressStore.CurrentMachineName, JobProgressStore.CurrentRole, Guid.NewGuid()), TimeSpan.Zero);
        Assert.Equal(1, await here.RecoverAsync());

        Task SilentAsync(string instance, TimeSpan silence)
        {
            var heard = DateTime.UtcNow - silence;
            return db.JobProgresses.Where(p => p.JobId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.InstanceId, instance).SetProperty(p => p.HeartbeatAt, heard));
        }
    }

    /// <summary>The database was away here, the row was closed, and nobody has queued the job yet: it is still the job of this process.</summary>
    [Fact]
    public async Task A_closed_row_of_a_job_that_still_runs_is_opened_again()
    {
        var process = await ProcessAsync(hold: true, beats: true);
        var id = await process.EnqueueAsync();
        await process.RunNowAsync(id);
        await process.Job.Started.Task.WaitAsync(Safety);

        await ClosedAsync(id);
        await UntilAsync(async () => await StateAsync(id) == "Running");
        Assert.Null(await ErrorAsync(id));

        process.Job.Hold!.SetResult();
        await process.IdleAsync();
        Assert.Equal("Succeeded", await StateAsync(id));
        Assert.Empty(await StoredAsync());
    }

    /// <summary>Another server has queued the job: this run neither says that the job is done nor tries again.</summary>
    /// <param name="fails">The run ends with a failure.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_whose_job_another_server_has_leaves_the_state_alone(bool fails)
    {
        var process = await ProcessAsync(hold: true, fails: fails ? new InvalidOperationException("refused") : null);
        var id = await process.EnqueueAsync();
        await process.RunNowAsync(id);
        await process.Job.Started.Task.WaitAsync(Safety);

        await using (var db = Context())
        {
            // In this order nobody can open the row in between.
            await db.PendingDelayedJobs.ExecuteDeleteAsync();
        }

        await ClosedAsync(id);
        process.Job.Hold!.SetResult();
        await UntilAsync(async () => (await process.Quartz.GetCurrentlyExecutingJobs()).Count == 0);

        Assert.Equal("Failed", await StateAsync(id));
        Assert.Equal("the server is silent", await ErrorAsync(id));
        Assert.Empty(await process.Quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup()));
        Assert.Equal(1, process.Job.Runs);
    }

    /// <summary>A failed job whose stored row stays would run again as one whose process has ended.</summary>
    /// <param name="beforeStart">It does not even start.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_job_fails_together_with_its_stored_row(bool beforeStart)
    {
        var refused = new InvalidOperationException("refused");
        var process = await ProcessAsync(cannotStart: beforeStart ? refused : null, fails: refused);
        process.Commands.CannotDelete = true;
        var id = await process.EnqueueAsync();
        for (var time = 0; time <= JobRetryPolicy.MaxRetryAttempts; time++)
        {
            await process.RunNowAsync(id);
            await process.IdleAsync();
        }

        Assert.NotEqual("Failed", await StateAsync(id));
        Assert.Equal([id], await StoredAsync());
    }

    /// <summary>Nobody wants a job that waits for a person: it is cancelled and does not come back.</summary>
    [Fact]
    public async Task A_job_that_waits_for_a_person_can_be_cancelled()
    {
        var process = await ProcessAsync();
        var ids = new List<string>();
        await using var db = Context();
        foreach (var ends in new[] { 4, 3 })
        {
            var id = $"{nameof(IRowWindowFetchJob)}~t{Guid.NewGuid():N}~{Guid.NewGuid():N}";
            ids.Add(id);
            await new JobProgressStore(db).QueueAsync(id, Code, DateTime.UtcNow, CancellationToken.None);

            // Not by the store: another process has saved it.
            var payload = QuartzDelayedJobRecovery.WithProcessEnds("{}", ends);
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO itg.PendingDelayedJob (JobId, JobCode, Payload, DueAt, Revision, CreatedAt)
                VALUES ({id}, {Code}, {payload}, SYSUTCDATETIME(), 0, SYSUTCDATETIME())
                """);
            await ClosedByTheStartAsync(id);
        }

        // The second one comes back by itself: that is no job a person decides about.
        await process.Jobs(db).CancelAsync(ids[1], CancellationToken.None);
        Assert.Equal("Failed", await StateAsync(ids[1]));
        Assert.Equal(1, await process.RecoverAsync());

        await process.Jobs(db).CancelAsync(ids[0], CancellationToken.None);

        Assert.Equal("Cancelled", await StateAsync(ids[0]));
        Assert.DoesNotContain(ids[0], await StoredAsync());
        Assert.False(await process.Jobs(db).RestartAsync(ids[0], CancellationToken.None));
    }

    /// <summary>What the sweep of another server leaves of a job of this process.</summary>
    private async Task ClosedAsync(string jobId)
    {
        await using var db = Context();
        Assert.Equal(1, await db.JobProgresses.Where(p => p.JobId == jobId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, "Failed").SetProperty(p => p.Error, "the server is silent")));
    }

    private static async Task UntilAsync(Func<Task<bool>> met)
    {
        for (var until = DateTime.UtcNow + Safety; !await met(); await Task.Delay(20))
        {
            Assert.True(DateTime.UtcNow < until, "It does not happen.");
        }
    }
}
