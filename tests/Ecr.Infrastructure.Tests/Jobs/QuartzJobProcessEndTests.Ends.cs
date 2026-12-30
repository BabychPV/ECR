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
    /// <param name="end">How the run ends.</param>
    [Theory]
    [InlineData("done")]
    [InlineData("failed")]
    [InlineData("waits for something")]
    public async Task A_run_whose_job_another_server_has_leaves_the_state_alone(string end)
    {
        var process = await ProcessAsync(hold: true, fails: end switch
        {
            "failed" => new InvalidOperationException("refused"),
            "done" => null,
            _ => new JobDeferredException(TimeSpan.FromHours(1), "in use"),
        });
        var id = await process.EnqueueAsync();
        await process.RunNowAsync(id);
        await process.Job.Started.Task.WaitAsync(Safety);

        await TakenAsync(id);
        process.Job.Hold!.SetResult();
        await UntilAsync(async () => (await process.Quartz.GetCurrentlyExecutingJobs()).Count == 0);

        Assert.Equal("Failed", await StateAsync(id));
        Assert.Equal("the server is silent", await ErrorAsync(id));
        Assert.Empty(await process.Quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup()));
        Assert.Equal(1, process.Job.Runs);
    }

    /// <summary>
    /// The same for a job that only waits: the minute sweep of its process opens its row, so the other server never queues it.
    /// </summary>
    [Fact]
    public async Task A_closed_row_of_a_job_that_waits_is_opened_again()
    {
        var process = await ProcessAsync();
        var id = await process.EnqueueAsync();
        await SilentAsync(id);
        await SweptAsync();
        Assert.Equal("Failed", await StateAsync(id));

        await using var db = Context();
        await process.Jobs(db).KeepAliveLocalJobsAsync(CancellationToken.None);

        Assert.Equal(("Queued", null), (await StateAsync(id), await ErrorAsync(id)));
        await SweptAsync();
        Assert.Equal("Queued", await StateAsync(id));
        Assert.Empty(await new QuartzDelayedJobStore(db).OrphansAsync(DateTime.UtcNow.AddHours(1), CancellationToken.None));

        await process.RunNowAsync(id);
        await process.Job.Started.Task.WaitAsync(Safety);
        await process.IdleAsync();
        Assert.Equal("Succeeded", await StateAsync(id));
    }

    /// <summary>A person cancels the job in the moment its start fails: it is cancelled, not tried again.</summary>
    [Fact]
    public async Task A_job_that_is_cancelled_while_its_start_fails_is_over()
    {
        var process = await ProcessAsync(cannotStart: new InvalidOperationException("refused"));
        var id = await process.EnqueueAsync();
        process.Commands.BeforeItFails = async () =>
        {
            Assert.True(await process.Quartz.Interrupt(new JobKey(id)));
            await UntilAsync(async () => (await process.Quartz.GetCurrentlyExecutingJobs()).All(e => e.CancellationToken.IsCancellationRequested));
        };
        await process.RunNowAsync(id);
        await UntilAsync(async () => await StateAsync(id) == "Cancelled" && (await StoredAsync()).Count == 0);
        await UntilAsync(async () => (await process.Quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Count == 0);
    }

    /// <summary>The other server has queued the waiting job before this one had its database again: it does not run here too. What was asked of the job here
    /// since then is only here: then it runs.
    /// </summary>
    /// <param name="asked">A request has joined the job here.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_waiting_job_that_another_server_has_runs_only_for_a_request_the_other_does_not_know(bool asked)
    {
        var process = await ProcessAsync();
        var id = await process.EnqueueAsync();
        await TakenAsync(id);
        if (asked)
        {
            QuartzPayloadMerges.Open(process.Quartz.SchedulerName, id, """{"rows":9}""", id);
        }

        await using var db = Context();
        await process.Jobs(db).KeepAliveLocalJobsAsync(CancellationToken.None);

        await process.RunNowAsync(id);
        await UntilAsync(async () => (await process.Quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Count == 0);

        Assert.Equal(asked ? 1 : 0, process.Job.Runs);
        if (asked)
        {
            Assert.Equal("""{"rows":9}""", await process.Job.Started.Task);
            Assert.Equal("Succeeded", await StateAsync(id));
            return;
        }

        Assert.Equal(("Failed", "the server is silent"), (await StateAsync(id), await ErrorAsync(id)));
    }

    /// <summary>The heart stops before the end of a failed job is written: a beat that finds the row closed would open it again.</summary>
    [Fact]
    public async Task The_heart_does_not_beat_while_the_failure_is_written()
    {
        var process = await ProcessAsync(fails: new InvalidOperationException("refused"), beats: true);
        process.Commands.DeleteTakes = TimeSpan.FromMilliseconds(500);
        var id = await process.EnqueueAsync();
        for (var time = 0; time <= JobRetryPolicy.MaxRetryAttempts; time++)
        {
            await process.RunNowAsync(id);
            await process.IdleAsync();
        }

        Assert.Equal("Failed", await StateAsync(id));
        Assert.Empty(await StoredAsync());
        Assert.Equal(0, process.Commands.BeatsMeanwhile);
    }

    /// <summary>
    /// A failed job whose stored row stays would run again as one whose process has ended. The two are written together or not at all; then nobody
    /// confirms the job, its row is closed, and a person can start it again. The pause before an attempt and that start are confirmed.
    /// </summary>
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
            Assert.True(await IsConfirmedAsync());
            await process.RunNowAsync(id);
            await process.IdleAsync();
        }

        Assert.NotEqual("Failed", await StateAsync(id));
        Assert.Equal([id], await StoredAsync());

        process.Commands.CannotDelete = false;
        Assert.False(await IsConfirmedAsync());
        await SweptAsync();
        Assert.Equal("Failed", await StateAsync(id));
        Assert.Equal(0, await process.RecoverAsync());
        Assert.Empty(await StoredAsync());

        // Far from its start, as in the queue of a busy service.
        (process.Commands.CannotStart, process.Job.Fails) = (null, null);
        await process.Quartz.Standby();
        await using (var db = Context())
        {
            Assert.True(await process.Jobs(db).RestartAsync(id, CancellationToken.None));
        }

        Assert.True(await IsConfirmedAsync());
        await process.Quartz.Start();
        await UntilAsync(async () => await StateAsync(id) == "Succeeded");

        async Task<bool> IsConfirmedAsync()
        {
            await SilentAsync(id);
            await using var db = Context();
            await process.Jobs(db).KeepAliveLocalJobsAsync(CancellationToken.None);
            return await db.JobProgresses.AnyAsync(p => p.JobId == id && p.HeartbeatAt > DateTime.UtcNow.AddMinutes(-5));
        }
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

    /// <summary>Nobody has confirmed the job for longer than a server may be silent.</summary>
    private async Task SilentAsync(string jobId)
    {
        await using var db = Context();
        var heard = DateTime.UtcNow - IJobProgressStore.StaleAfter - TimeSpan.FromMinutes(1);
        Assert.Equal(1, await db.JobProgresses.Where(p => p.JobId == jobId).ExecuteUpdateAsync(s => s.SetProperty(p => p.HeartbeatAt, heard)));
    }

    /// <summary>The minute sweep of any server.</summary>
    private async Task SweptAsync()
    {
        await using var db = Context();
        await new AbandonedWorkSweeper(db, new JobProgressStore(db)).SweepAsync("the server is silent", DateTime.UtcNow, purge: false, CancellationToken.None);
    }

    /// <summary>Another server has closed the job and queued it. In this order nobody can open the row in between.</summary>
    private async Task TakenAsync(string jobId)
    {
        await using (var db = Context())
        {
            await db.PendingDelayedJobs.ExecuteDeleteAsync();
        }

        await ClosedAsync(jobId);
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
