// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.EndedJobs.cs
using System.Collections.Specialized;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Quartz.Impl;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-common-column-freshness: the job of an edit ends without its result, in many cases without running any code of its own. The months that
/// read the edit are marked in both queues, an approved one (March) too: its number stays, and it is out of date.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>How the job ends.</summary>
    public enum Ending
    {
        /// <summary>A person cancels it while it waits.</summary>
        CancelledWaiting,

        /// <summary>A person cancels it while it runs.</summary>
        CancelledRunning,

        /// <summary>Its workers died too often; it never came to its code.</summary>
        WorkerLost,

        /// <summary>The last attempt fails.</summary>
        Failed,
    }

    [Theory]
    [InlineData(Ending.CancelledWaiting, "Cancelled")]
    [InlineData(Ending.CancelledRunning, "Cancelled")]
    [InlineData(Ending.WorkerLost, "Failed")]
    [InlineData(Ending.Failed, "Failed")]
    public async Task A_job_of_the_queue_in_the_database_that_ends_without_its_result_leaves_the_marks(Ending ending, string state)
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        await ApproveAsync(s, Mar);
        await PurgeQueueAsync();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HostAsync(s, ending, running);
        try
        {
            string id;
            await using (var scope = host.CreateAsyncScope())
            {
                id = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                    $"ends-{s.Doc.DocumentId}", EditOf(s), CancellationToken.None);
            }

            Assert.Equal(None, await MarkedAsync(s));
            if (ending == Ending.CancelledWaiting)
            {
                await CancelAsync(host, id);
            }
            else
            {
                if (ending == Ending.WorkerLost)
                {
                    await LoseTheWorkerAsync(id);
                }

                using var worker = WorkerOf(host);
                await worker.StartAsync(CancellationToken.None);
                if (ending == Ending.CancelledRunning)
                {
                    await running.Task.WaitAsync(Patience);
                    await CancelAsync(host, id);
                }

                await WaitAsync(async () => await StateAsync(id) == state, $"The job is not {state}.");
                await WaitAsync(async () => (await MarkedAsync(s)).Count > 0, "No month is marked.");
                await worker.StopAsync(CancellationToken.None);
            }

            Assert.Equal(state, await StateAsync(id));
            Assert.Equal(LaterMonths, await MarkedAsync(s)); // One mark, not one per attempt.
            Assert.True(await StaleAsync(s, Mar));
        }
        finally
        {
            await PurgeQueueAsync();
        }
    }

    /// <summary>
    /// The marks are there before the queue closes the job: a process that dies between the two leaves a job that is taken over, not one that is
    /// over and says nothing.
    /// </summary>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(Ending.CancelledRunning, nameof(IJobQueue.AcknowledgeCancelAsync))]
    [InlineData(Ending.WorkerLost, nameof(IJobQueue.ExpireEndedAsync))]
    [InlineData(Ending.Failed, nameof(IJobQueue.FailAsync))]
    public async Task The_marks_are_written_before_the_job_is_closed(Ending ending, string closing)
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        await PurgeQueueAsync();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HostAsync(
            s, ending, running,
            queue => WatchedQueue.Around(queue, closing, () =>
            {
                using var db = s.Builder.CreateContext();
                marked.TrySetResult(db.Database.SqlQuery<int>(
                        $"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {CellChangeOrigins.ReadByOtherMonth}")
                    .Single());
            }));
        try
        {
            string id;
            await using (var scope = host.CreateAsyncScope())
            {
                id = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                    $"ends-{s.Doc.DocumentId}", EditOf(s), CancellationToken.None);
            }

            if (ending == Ending.WorkerLost)
            {
                await LoseTheWorkerAsync(id);
            }

            using var worker = WorkerOf(host);
            await worker.StartAsync(CancellationToken.None);
            if (ending == Ending.CancelledRunning)
            {
                await running.Task.WaitAsync(Patience);
                await CancelAsync(host, id);
            }

            Assert.Equal(LaterMonths.Length, await marked.Task.WaitAsync(Patience));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            await PurgeQueueAsync();
        }
    }

    [Theory]
    [InlineData(Ending.CancelledRunning)]
    [InlineData(Ending.Failed)]
    public async Task A_job_of_the_queue_in_memory_that_ends_without_its_result_leaves_the_marks(Ending ending)
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        await ApproveAsync(s, Mar);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HostAsync(s, ending, running);
        using var cancel = new CancellationTokenSource();
        var job = Task.Run(() => new QuartzJobAdapter(host, NullLogger<QuartzJobAdapter>.Instance).Execute(LastAttempt(s, cancel.Token)));
        if (ending == Ending.Failed)
        {
            await Assert.ThrowsAsync<JobExecutionException>(() => job.WaitAsync(Patience));
        }
        else
        {
            await running.Task.WaitAsync(Patience);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.WaitAsync(Patience)); // The adapter passes it on to Quartz.
        }

        Assert.Equal(LaterMonths, (await MarkedAsync(s)).Distinct());
        Assert.True(await StaleAsync(s, Mar));
    }

    [Fact]
    public async Task A_job_cancelled_while_it_waits_in_memory_leaves_the_marks()
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        await using var host = await HostAsync(s, Ending.CancelledWaiting, new TaskCompletionSource());
        var factory = new StdSchedulerFactory(new NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-tests-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "1",
        });
        var quartz = await factory.GetScheduler(); // Not started: the job waits.
        try
        {
            var jobs = new QuartzJobScheduler(factory, scopes: host.GetRequiredService<IServiceScopeFactory>());
            var id = await jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>($"ends-{s.Doc.DocumentId}", EditOf(s), CancellationToken.None);
            Assert.Equal(None, await MarkedAsync(s));
            await jobs.CancelAsync(id, CancellationToken.None);
        }
        finally
        {
            await quartz.Shutdown(waitForJobsToComplete: false);
        }

        Assert.Equal(LaterMonths, await MarkedAsync(s));
    }

    /// <summary>A failed attempt is repeated: the numbers of the other months may still be right in a moment.</summary>
    [Fact]
    public async Task An_attempt_that_is_repeated_marks_nothing()
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        await using var db = s.Builder.CreateContext();
        var job = await JobOfEditAsync(db, s, Ending.Failed, new TaskCompletionSource());
        await Assert.ThrowsAsync<TimeoutException>(
            () => job.ExecuteAsync(EditOf(s), Substitute.For<IJobProgress>(), CancellationToken.None));

        Assert.Equal(None, await MarkedAsync(s));
    }

    /// <summary>What the marks add to the job of an edit of a year: the same with one methodology and with ten.</summary>
    [Fact]
    public async Task The_price_of_the_marks_in_the_job_does_not_grow_with_the_methodologies()
    {
        var costs = new Dictionary<int, (int Without, int With)>();
        foreach (var bindings in new[] { 0, 1, 10 })
        {
            var s = await ArrangeAsync(reads: Reads.OtherColumn);
            await BindAsync(s, bindings);
            await CommandsAsync(s, marks: true); // The first run fills what the process remembers.
            costs[bindings] = (await CommandsAsync(s, marks: false), await CommandsAsync(s, marks: true));
        }

        output.WriteLine("Commands of the job, year document: " + string.Join(
            "; ", costs.Select(c => $"{c.Key} methodologies: without marks {c.Value.Without}, with marks {c.Value.With}")));
        Assert.Equal(costs[1].With - costs[1].Without, costs[10].With - costs[10].Without);
        Assert.InRange(costs[0].With - costs[0].Without, 0, 3);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static FormulaRecalculationRequest EditOf(Scenario s)
        => new(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.MonthColumn)]);

    private static JobWorker WorkerOf(ServiceProvider host)
        => new(
            host.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = JobLanes.All,
                Role = JobProgressStore.CurrentRole,
                PollInterval = TimeSpan.FromMilliseconds(50),
                RenewInterval = TimeSpan.FromMilliseconds(100),
                RetryDelay = _ => TimeSpan.FromMilliseconds(50),
                SettleRetryDelay = _ => TimeSpan.FromMilliseconds(50),
            },
            host.GetRequiredService<JobQueueSignal>(), NullLogger<JobWorker>.Instance);

    /// <summary>The real queue; it says when a method is about to be called.</summary>
    public class WatchedQueue : DispatchProxy
    {
        private IJobQueue _queue = null!;
        private string _method = string.Empty;
        private Action _before = null!;

        /// <summary>Wraps the queue.</summary>
        /// <param name="queue">The queue.</param>
        /// <param name="method">Method.</param>
        /// <param name="before">Called before it.</param>
        public static IJobQueue Around(IJobQueue queue, string method, Action before)
        {
            var proxy = Create<IJobQueue, WatchedQueue>();
            var watched = (WatchedQueue)(object)proxy;
            (watched._queue, watched._method, watched._before) = (queue, method, before);
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == _method)
            {
                _before();
            }

            return targetMethod.Invoke(_queue, args);
        }
    }

    private async Task<ServiceProvider> HostAsync(
        Scenario s, Ending ending, TaskCompletionSource running, Func<IJobQueue, IJobQueue>? watch = null, IMetadataCache? metadata = null)
    {
        metadata ??= await MetadataAsync(s);
        var services = new ServiceCollection();
        services.AddScoped(_ => sql.CreateContext());
        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<IJobQueue>(p =>
        {
            var queue = new DbJobQueue(p.GetRequiredService<EcrDbContext>(), p.GetRequiredService<IClock>());
            return watch is null ? queue : watch(queue);
        });
        services.AddScoped<JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(p => p.GetRequiredService<JobLeaseContext>());
        services.AddSingleton<JobQueueSignal>();
        services.AddScoped(_ => new QuartzJobScheduler(null));
        services.AddScoped<DbBackgroundJobScheduler>();
        services.AddScoped<IBackgroundJobScheduler>(p => p.GetRequiredService<DbBackgroundJobScheduler>());
        services.AddScoped(p => Marks(p.GetRequiredService<EcrDbContext>(), s, metadata: metadata));
        services.AddScoped<FailedFormulaJobMarks>();
        services.AddScoped<IFormulaRecalculationJob>(
            p => JobOfEdit(p.GetRequiredService<EcrDbContext>(), s, ending, running, p.GetRequiredService<ReaderMonthMarks>()));
        return services.BuildServiceProvider();
    }

    private static async Task<FormulaRecalculationJob> JobOfEditAsync(EcrDbContext db, Scenario s, Ending ending, TaskCompletionSource running)
        => JobOfEdit(db, s, ending, running, Marks(db, s, metadata: await MetadataAsync(s)));

    /// <summary>The real job; it fails at its end, or waits there for the cancellation.</summary>
    private static FormulaRecalculationJob JobOfEdit(
        EcrDbContext db, Scenario s, Ending ending, TaskCompletionSource running, ReaderMonthMarks? marks)
    {
        var hook = Substitute.For<IRecalculationCompletionHook>();
        hook.OnCellsEditedAsync(default!, default).ReturnsForAnyArgs(call =>
        {
            if (ending != Ending.CancelledRunning)
            {
                throw new TimeoutException("The job fails.");
            }

            return running.TrySetResult() ? Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()) : Task.CompletedTask;
        });
        return new FormulaRecalculationJob(
            FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db, completionHook: hook, readerMonths: marks);
    }

    private static IJobExecutionContext LastAttempt(Scenario s, CancellationToken ct)
    {
        var detail = Substitute.For<IJobDetail>();
        detail.Key.Returns(new JobKey($"ends-{Guid.NewGuid():N}"));
        detail.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, typeof(IFormulaRecalculationJob).FullName! },
            { QuartzJobScheduler.PayloadKey, JsonSerializer.Serialize(EditOf(s)) },
        });
        var trigger = Substitute.For<ITrigger>();
        trigger.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.RetryAttemptKey, QuartzJobAdapter.MaxRetryAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(detail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(Substitute.For<IScheduler>());
        context.CancellationToken.Returns(ct);
        return context;
    }

    private static async Task CancelAsync(ServiceProvider host, string jobId)
    {
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().CancelAsync(jobId, CancellationToken.None);
    }

    /// <summary>A worker took the job and is gone; it was given to others as often as it may be.</summary>
    private async Task LoseTheWorkerAsync(string jobId)
    {
        await using var db = sql.CreateContext();
        var claimed = await new DbJobQueue(db, new SystemClock())
            .ClaimAsync(JobLanes.All, "host/dead", JobQueueLimits.DefaultLease, CancellationToken.None);
        Assert.Equal(jobId, claimed?.Claim.JobId);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.JobProgress SET LeaseUntil = DATEADD(second, -5, SYSUTCDATETIME()), ReclaimCount = 1000 WHERE JobId = {jobId}");
    }

    private static async Task ApproveAsync(Scenario s, int period)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
             VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {period}, {(byte)DocumentStatus.Approved}, SYSUTCDATETIME())
             """);
    }

    private async Task PurgeQueueAsync()
    {
        await using var db = sql.CreateContext();
        await db.JobProgresses.Where(p => p.Lane != null).ExecuteDeleteAsync();
    }

    private async Task<string?> StateAsync(string jobId)
    {
        await using var db = sql.CreateContext();
        return await db.JobProgresses.Where(p => p.JobId == jobId).Select(p => p.State).SingleOrDefaultAsync();
    }

    private static async Task WaitAsync(Func<Task<bool>> done, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(clock.Elapsed < Patience, message);
            await Task.Delay(50);
        }
    }

    /// <summary>The document has this many methodologies in all, each with a published version of the same kind.</summary>
    private static async Task BindAsync(Scenario s, int count)
    {
        await using var db = s.Builder.CreateContext();
        if (count == 0)
        {
            await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.IsActive, false));
        }

        for (var n = 1; n < count; n++)
        {
            var version = await AddMethodologyAsync(db);
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[2], version.MethodologyId, "OUT", "{}"));
            await db.SaveChangesAsync();
        }
    }

    private async Task<int> CommandsAsync(Scenario s, bool marks)
    {
        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var job = new FormulaRecalculationJob(
            FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db,
            readerMonths: marks ? Marks(db, s, metadata: await MetadataAsync(s)) : null);
        await job.ExecuteAsync(EditOf(s), Substitute.For<IJobProgress>(), CancellationToken.None);
        return counter.Count;
    }
}
