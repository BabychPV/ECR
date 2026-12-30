using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Observability;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.Matchers;
using Quartz.Spi;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F372: a delayed job that is no recalculation is nowhere but in its stored row. It outlives the end of the process between its start and its end, and a
/// database that is away at its start; one that ends the process again and again stops and waits for a person.
/// </summary>
/// <remarks>
/// Mutations, each red: the row is deleted at the start; a failure before the start is not caught; no limit; no growing delay; the payload that is queued
/// again has the number; a merge drops the number; the purge takes the job away; a stop leaves the attempt; a job this process has is queued twice.
/// A job of another server is queued at once; a closed row of a running job stays closed; "Succeeded" is written over a job another server has; a job that
/// another server has is tried again, or waits again; it is not asked before the start; a waiting job stays closed; a job that is over is confirmed; a job
/// that has failed here is queued as one whose process has ended; the heart beats while the end is written; the state and the stored row of a failed job are two writes; a job that waits for a person cannot be cancelled; the
/// failure before the start is not counted.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F372")]
public sealed partial class QuartzJobProcessEndTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(30);

    private static readonly string Code = typeof(IRowWindowFetchJob).FullName!;

    private readonly List<IScheduler> schedulers = [];

    private readonly List<TaskCompletionSource> held = [];

    public async Task InitializeAsync()
    {
        await using var db = Context();
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var hold in held)
        {
            hold.TrySetResult();
        }

        foreach (var scheduler in schedulers)
        {
            await scheduler.Shutdown(waitForJobsToComplete: false);
        }

        await using var db = Context();
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
    }

    [Fact]
    public async Task A_job_whose_process_ends_while_it_runs_runs_again()
    {
        var first = await ProcessAsync(hold: true);
        var id = await first.EnqueueAsync();
        await first.RunNowAsync(id);
        await first.Job.Started.Task.WaitAsync(Safety);
        Assert.Equal([id], await StoredAsync());

        // The process is gone in the middle: nothing of it writes any more, and the next start closes its row.
        await ClosedByTheStartAsync(id);
        var second = await ProcessAsync();
        Assert.Equal(1, await second.RecoverAsync());

        var again = Assert.Single(await StoredAsync());
        Assert.NotEqual(id, again);
        Assert.Equal(1, await EndsAsync(again));
        Assert.InRange(await second.WaitsAsync(again), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(61));

        await second.RunNowAsync(again);
        Assert.Equal("""{"rows":7}""", await second.Job.Started.Task.WaitAsync(Safety));
        await second.IdleAsync();
        Assert.Empty(await StoredAsync());
        Assert.Equal("Succeeded", await StateAsync(again));
        Assert.Equal(1, second.Job.Runs);
    }

    [Fact]
    public async Task A_job_waits_longer_each_time_its_process_ends_and_after_five_times_for_a_person()
    {
        var id = $"{nameof(IRowWindowFetchJob)}~t{Guid.NewGuid():N}~{Guid.NewGuid():N}";
        await using (var db = Context())
        {
            await new JobProgressStore(db).QueueAsync(id, Code, DateTime.UtcNow, CancellationToken.None);
            await new QuartzDelayedJobStore(db).SaveAsync(id, Code, """{"rows":7}""", DateTime.UtcNow, null, DateTime.UtcNow, CancellationToken.None);
        }

        var waits = new List<int>();
        for (var end = 1; end <= 4; end++)
        {
            await ClosedByTheStartAsync(id);
            var next = await ProcessAsync();
            Assert.Equal(1, await next.RecoverAsync());
            id = Assert.Single(await StoredAsync());
            Assert.Equal(end, await EndsAsync(id));
            waits.Add((int)Math.Round((await next.WaitsAsync(id)).TotalMinutes));
            await next.Quartz.Shutdown(waitForJobsToComplete: false);
        }

        Assert.Equal([1, 5, 15, 60], waits);

        // The fifth end. No later pass queues it, and the purge of old jobs leaves it in the list.
        await ClosedByTheStartAsync(id);
        var last = await ProcessAsync();
        for (var pass = 0; pass < 3; pass++)
        {
            Assert.Equal(0, await last.RecoverAsync());
            Assert.Empty(await last.Quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup()));
            Assert.Equal([id], await StoredAsync());
        }

        await using (var db = Context())
        {
            var row = await db.JobProgresses.AsNoTracking().SingleAsync(p => p.JobId == id);
            Assert.Equal("Failed", row.State);
            Assert.Contains("jobs.processEndsTooOften", row.Error, StringComparison.Ordinal);
            var longAgo = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await db.JobProgresses.Where(p => p.JobId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.UpdatedAt, longAgo).SetProperty(p => p.HeartbeatAt, longAgo));
            await new JobProgressStore(db).PurgeFinishedAsync(longAgo.AddMonths(1), 1000, CancellationToken.None);
        }

        Assert.Equal("Failed", await StateAsync(id));

        // A person starts it, the process ends once more: it does not come back by itself.
        last.Job.Hold = Held();
        await using (var db = Context())
        {
            Assert.Equal("""{"rows":7}""", await last.Jobs(db).GetPayloadJsonAsync(id, CancellationToken.None));
            Assert.True(await last.Jobs(db).RestartAsync(id, CancellationToken.None));
        }

        Assert.Equal("""{"rows":7}""", await last.Job.Started.Task.WaitAsync(Safety));
        Assert.Equal([id], await StoredAsync());
        await ClosedByTheStartAsync(id);
        var after = await ProcessAsync();
        Assert.Equal(0, await after.RecoverAsync());
        Assert.Contains("jobs.processEndsTooOften", await ErrorAsync(id), StringComparison.Ordinal);

        // And once again; now it ends.
        await using (var db = Context())
        {
            Assert.True(await after.Jobs(db).RestartAsync(id, CancellationToken.None));
        }

        await after.Job.Started.Task.WaitAsync(Safety);
        await after.IdleAsync();
        Assert.Empty(await StoredAsync());
        Assert.Equal("Succeeded", await StateAsync(id));
    }

    /// <summary>What keeps the job from starting: a database that is away uses up no attempt, whatever its number; anything else is a failed attempt.</summary>
    /// <param name="away">The database is away.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_that_cannot_start_comes_back(bool away)
    {
        using var counted = new InfrastructureMetricsCapture(Code);
        var process = await ProcessAsync(cannotStart: away ? new TimeoutException("the database does not answer") : new InvalidOperationException("refused"));
        var id = await process.EnqueueAsync();
        for (var time = 0; time < 5; time++)
        {
            await process.RunNowAsync(id);
            await process.IdleAsync();
            if (!away && time == JobRetryPolicy.MaxRetryAttempts)
            {
                Assert.Equal("Failed", await StateAsync(id));
                Assert.Empty(await StoredAsync());
                Assert.Equal("error", Assert.Single(counted.Of(InfrastructureMetrics.JobFailed))["reason"]);
                return;
            }

            Assert.True(await process.WaitsAsync(id) > TimeSpan.FromSeconds(5));
            Assert.Equal([id], await StoredAsync());
            Assert.NotEqual("Failed", await StateAsync(id));
        }

        process.Commands.CannotStart = null;
        await process.RunNowAsync(id);
        await process.Job.Started.Task.WaitAsync(Safety);
        await process.IdleAsync();
        Assert.Equal("Succeeded", await StateAsync(id));
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task An_ordinary_stop_is_no_end_of_the_process()
    {
        var process = await ProcessAsync(hold: true);
        var id = await process.EnqueueAsync();
        await process.RunNowAsync(id);
        await process.Job.Started.Task.WaitAsync(Safety);
        await using (var db = Context())
        {
            await process.Jobs(db).StandbyAsync(CancellationToken.None);
            Assert.Equal(1, await new QuartzDelayedJobStore(db).StoppingAsync(JobProgressStore.CurrentInstanceId, CancellationToken.None));
            Assert.Equal(1, await process.Jobs(db).InterruptAllAsync(recalculationsStored: true, CancellationToken.None));
        }

        await process.IdleAsync();
        Assert.Equal("Queued", await StateAsync(id));
        Assert.Equal([id], await StoredAsync());

        await ClosedByTheStartAsync(id, ran: false);
        var next = await ProcessAsync();
        Assert.Equal(1, await next.RecoverAsync());
        Assert.Equal(0, await EndsAsync(Assert.Single(await StoredAsync())));
    }

    /// <summary>The database was away for so long that another server has closed the row; the job itself still waits here.</summary>
    [Fact]
    public async Task A_job_this_process_still_has_is_not_queued_twice()
    {
        var process = await ProcessAsync();
        var id = await process.EnqueueAsync();
        await ClosedByTheStartAsync(id, ran: false);

        Assert.Equal(0, await process.RecoverAsync());

        Assert.Equal(id, Assert.Single(await process.Quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Name);
        Assert.Equal([id], await StoredAsync());
    }

    [Fact]
    public async Task A_request_that_joins_the_job_keeps_the_number()
    {
        var process = await ProcessAsync();
        var (old, id) = ($"{nameof(IRowWindowFetchJob)}~t~{Guid.NewGuid():N}", await process.EnqueueAsync());
        await using var db = Context();
        var store = new QuartzDelayedJobStore(db);
        await store.SaveAsync(old, Code, "{}", DateTime.UtcNow, null, DateTime.UtcNow, CancellationToken.None);
        Assert.True(await store.ReplaceAsync(old, id, 3, CancellationToken.None));

        await store.UpdateAsync(id, """{"rows":8}""", long.MaxValue, null, CancellationToken.None);

        Assert.Equal(3, await EndsAsync(id));
        Assert.Contains("\"rows\":8", (await db.PendingDelayedJobs.AsNoTracking().SingleAsync()).Payload, StringComparison.Ordinal);
    }

    // ───────────────────────────── the stand ─────────────────────────────

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<List<string>> StoredAsync()
    {
        await using var db = Context();
        return await db.PendingDelayedJobs.Select(p => p.JobId).ToListAsync();
    }

    private async Task<int> EndsAsync(string jobId)
    {
        await using var db = Context();
        return QuartzDelayedJobRecovery.ProcessEndsOf((await db.PendingDelayedJobs.AsNoTracking().SingleAsync(p => p.JobId == jobId)).Payload);
    }

    private async Task<string?> StateAsync(string jobId)
    {
        await using var db = Context();
        return (await new JobProgressStore(db).FindAsync(jobId, CancellationToken.None))?.State;
    }

    private async Task<string?> ErrorAsync(string jobId)
    {
        await using var db = Context();
        return (await new JobProgressStore(db).FindAsync(jobId, CancellationToken.None))?.Error;
    }

    /// <summary>What the next start leaves of a job of a process that is gone.</summary>
    private async Task ClosedByTheStartAsync(string jobId, bool ran = true)
    {
        await using var db = Context();
        var row = await db.JobProgresses.SingleAsync(p => p.JobId == jobId);
        if (ran)
        {
            row.Begin(DateTime.UtcNow);
        }

        row.Finish("Failed", "the application was restarted", DateTime.UtcNow);
        await db.SaveChangesAsync();
    }

    private TaskCompletionSource Held()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held.Add(hold);
        return hold;
    }

    private async Task<Process> ProcessAsync(bool hold = false, Exception? cannotStart = null, Exception? fails = null, bool beats = false)
    {
        var job = new RecordingJob { Hold = hold ? Held() : null, Fails = fails };
        var commands = new Commands { CannotStart = cannotStart };
        var services = new ServiceCollection();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IRowWindowFetchJob>(job);
        services.AddScoped(_ => new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options));
        services.AddScoped<IJobProgressStore>(p => new JobProgressStore(p.GetRequiredService<EcrDbContext>()));
        services.AddScoped<QuartzDelayedJobStore>();
        if (beats)
        {
            services.AddSingleton(new JobHeartbeatSettings(TimeSpan.FromMilliseconds(50)));
        }

        var factory = new StdSchedulerFactory(new NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-f372-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "2",
        });
        var quartz = await factory.GetScheduler();
        schedulers.Add(quartz);
        quartz.JobFactory = new AdapterFactory(services.BuildServiceProvider());
        await quartz.Start();
        return new Process(factory, quartz, job, commands, Context);
    }

    private sealed record Process(
        StdSchedulerFactory Factory, IScheduler Quartz, RecordingJob Job, Commands Commands, Func<EcrDbContext> Context)
    {
        public QuartzJobScheduler Jobs(EcrDbContext db)
            => new(Factory, new JobProgressStore(db), new SystemClock(), delayed: new QuartzDelayedJobStore(db));

        /// <summary>A job far from its time: the test says when it runs.</summary>
        public async Task<string> EnqueueAsync()
        {
            await using var db = Context();
            return await Jobs(db).EnqueueCoalescedDelayedAsync<IRowWindowFetchJob>(
                $"t{Guid.NewGuid():N}", new { Rows = 7 }, TimeSpan.FromHours(2), CancellationToken.None);
        }

        public async Task<int> RecoverAsync()
        {
            await using var db = Context();
            return await QuartzDelayedJobRecovery.RecoverAsync(
                new QuartzDelayedJobStore(db), Jobs(db), new SystemClock(), null, CancellationToken.None);
        }

        public async Task RunNowAsync(string jobId)
        {
            var trigger = Assert.Single(await Quartz.GetTriggersOfJob(new JobKey(jobId)));
            Assert.NotNull(await Quartz.RescheduleJob(
                trigger.Key, TriggerBuilder.Create().ForJob(jobId).UsingJobData(trigger.JobDataMap).StartNow().Build()));
        }

        /// <summary>How long until the job starts.</summary>
        public async Task<TimeSpan> WaitsAsync(string jobId)
            => Assert.Single(await Quartz.GetTriggersOfJob(new JobKey(jobId))).GetNextFireTimeUtc()!.Value - DateTimeOffset.UtcNow;

        /// <summary>Nothing runs, and nothing starts at once.</summary>
        public async Task IdleAsync()
        {
            for (var until = DateTime.UtcNow + Safety; ; await Task.Delay(20))
            {
                var soon = false;
                foreach (var key in await Quartz.GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup()))
                {
                    soon |= (await Quartz.GetTrigger(key))?.GetNextFireTimeUtc() is not { } next || next < DateTimeOffset.UtcNow.AddSeconds(5);
                }

                if (!soon && (await Quartz.GetCurrentlyExecutingJobs()).Count == 0)
                {
                    return;
                }

                Assert.True(DateTime.UtcNow < until, "The jobs do not end.");
            }
        }
    }

    /// <summary>A write of the jobs fails: that of the start of a job, or the end of its stored row; or that end takes long.</summary>
    private sealed class Commands : SaveChangesInterceptor, IDbCommandInterceptor
    {
        private volatile bool ending;

        public bool CannotDelete { get; set; }

        /// <summary>So long the end of a stored row takes.</summary>
        public TimeSpan DeleteTakes { get; set; }

        /// <summary>Heartbeats that were sent between the writing of a failure and the end of its stored row.</summary>
        public int BeatsMeanwhile { get; private set; }

        public Exception? CannotStart { get; set; }

        /// <summary>What happens just before the start fails.</summary>
        public Func<Task>? BeforeItFails { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (CannotStart is { } ex && eventData.Context!.ChangeTracker.Entries<JobProgress>().Any(e => e.Entity.State == "Running"))
            {
                await (BeforeItFails?.Invoke() ?? Task.CompletedTask);
                throw ex;
            }

            ending |= eventData.Context!.ChangeTracker.Entries<JobProgress>().Any(e => e.Entity.State == "Failed" && e.State == EntityState.Modified);
            return result;
        }

        public async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.StartsWith("DELETE FROM itg.PendingDelayedJob", StringComparison.Ordinal))
            {
                BeatsMeanwhile += ending ? 1 : 0;
                return result;
            }

            if (CannotDelete)
            {
                throw new InvalidOperationException("refused");
            }

            await Task.Delay(DeleteTakes, cancellationToken);
            ending = false;
            return result;
        }
    }

    private sealed class AdapterFactory(IServiceProvider provider) : IJobFactory
    {
        public IJob NewJob(TriggerFiredBundle bundle, IScheduler scheduler)
            => new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance);

        public void ReturnJob(IJob job)
        {
        }
    }

    private sealed class RecordingJob : IRowWindowFetchJob
    {
        private readonly ConcurrentQueue<string> payloads = new();

        public int Runs => payloads.Count;

        /// <summary>The job runs until this ends, or it is told to stop.</summary>
        public TaskCompletionSource? Hold { get; set; }

        /// <summary>The job fails with this when it is not held any more.</summary>
        public Exception? Fails { get; set; }

        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            var body = payload is JsonElement element ? element.GetRawText() : payload?.ToString() ?? string.Empty;
            payloads.Enqueue(body);
            Started.TrySetResult(body);
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(ct);
            }

            if (Fails is { } ex)
            {
                throw ex;
            }
        }

        public Task<IReadOnlyCollection<int>> FetchPortionAsync(
            RowWindowFetchRequest request, DateTime? triedSince, IJobProgress progress, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
