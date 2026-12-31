using System.Data.Common;
using System.Net;
using System.Text.Json;
using Ecr.Api.Startup;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Quartz;
using Xunit;

namespace Ecr.Api.Tests;

public abstract partial class DependentMonthsTestsBase
{
    /// <summary>How the process ends.</summary>
    public enum ProcessEnd
    {
        /// <summary>The service is stopped while the job waits.</summary>
        StoppedWhileWaiting,

        /// <summary>The service is stopped while the job runs: it is cancelled.</summary>
        StoppedWhileRunning,

        /// <summary>The service is stopped while the job runs, and the database refuses to store what is left for the next process.</summary>
        StoppedAndNotStored,

        /// <summary>The job waits, and the scheduler starts it after the running jobs have been told to stop.</summary>
        StartedAfterTheSignal,

        /// <summary>The same, and the database refuses to store what is left for the next process: the open row is all there is.</summary>
        StartedAfterTheSignalAndNotStored,

        /// <summary>The job runs and does not listen: it goes on after it was told to stop.</summary>
        NotListening,

        /// <summary>The process dies while the job runs: nothing is written any more.</summary>
        Killed,
    }
}

/// <summary>
/// fx-memory-queue-lost-on-restart: with the queue in memory a recalculation that is queued or running is gone with the process. The month
/// of another sheet that reads the changed value may not be approved with the old number, and the new process calculates it.
/// </summary>
[Collection("SqlServer")]
public sealed partial class DependentMonthsRestartTests(SqlServerFixture sql) : DependentMonthsTestsBase(sql)
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    [InlineData(ProcessEnd.StoppedWhileWaiting)]
    [InlineData(ProcessEnd.StoppedWhileRunning)]
    [InlineData(ProcessEnd.StoppedAndNotStored)]
    [InlineData(ProcessEnd.StartedAfterTheSignal)]
    [InlineData(ProcessEnd.StartedAfterTheSignalAndNotStored)]
    [InlineData(ProcessEnd.NotListening)]
    [InlineData(ProcessEnd.Killed)]
    public async Task Recalculation_lost_with_the_process_holds_the_month_and_is_done_by_the_next_one(ProcessEnd end)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        await ShowInReaderAsync(s).ConfigureAwait(true);
        var sheet = s.ReaderSheet!.Value.Id;
        var approverName = await AddApproverAsync(s).ConfigureAwait(true);

        // The base is shared: another test may have left a job open.
        var ofAnother = await LeaveJobOfAnotherTestAsync(s).ConfigureAwait(true);

        // The number of the reader before the change that will be lost.
        using (var settled = Boot())
        {
            using var writer = await SignInAsync(settled, s.Writer).ConfigureAwait(true);
            _ = await ExpectAsync(settled, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 50m))).ConfigureAwait(true);
            await DocumentRecalculationWait.UntilSettledAsync(settled, s.Doc.DocumentId, March).ConfigureAwait(true);
            await UntilNothingIsOpenAsync(s).ConfigureAwait(true);
            await KeepSubmittedAsync(settled, s, sheet).ConfigureAwait(true);
        }

        await CloseWhatIsDoneAsync(s).ConfigureAwait(true);

        Assert.Equal([(March, 50m)], await ShownAsync(s, otherSheet: true).ConfigureAwait(true));
        await SetStatusAsync(s, month: 3, DocumentStatus.Submitted, sheet).ConfigureAwait(true);

        await LoseTheJobAsync(s, end).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(1, await db.JobProgresses.Where(j => j.JobId == ofAnother).ExecuteDeleteAsync().ConfigureAwait(true));
        }

        Assert.Equal([(March, 50m)], await ShownAsync(s, otherSheet: true).ConfigureAwait(true));

        // The new process: nobody has asked for anything yet.
        using var app = Boot();
        using var approver = await SignInAsync(app, approverName).ConfigureAwait(true);
        var token = await SeenAsync(approver, s, sheet).ConfigureAwait(true);
        using var answer = await ApproveMarchAsync(approver, s, sheet, token).ConfigureAwait(true);
        var text = $"{end}: approval {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync().ConfigureAwait(true)}";

        await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, March).ConfigureAwait(true);
        var shown = await ShownAsync(s, otherSheet: true).ConfigureAwait(true);
        var status = await StatusAsync(s, sheet).ConfigureAwait(true);
        text = $"{text}\nMarch {status}, {string.Join(",", shown)}\n{app.ErrorsText}";

        // Approved only when the new number was there already.
        Assert.True(shown is [(March, 77m)], $"The new process has not calculated the change. {text}");
        Assert.True(
            status == DocumentStatus.Submitted ? !answer.IsSuccessStatusCode : answer.IsSuccessStatusCode, $"The answer is not the state. {text}");
    }
}

public abstract partial class DependentMonthsTestsBase
{
    /// <summary>
    /// Stores the content of March as its submission does. Without it the approval takes the sheet for a changed one, calculates it itself,
    /// and the lost job is not seen.
    /// </summary>
    private protected static async Task KeepSubmittedAsync(EcrApiFactory app, Scenario s, int sheet)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var content = scope.ServiceProvider.GetRequiredService<ApprovalSnapshotRefresh>();
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
            async ct =>
            {
                await content.EnterAsync(s.Doc.DocumentId, sheet, new PeriodKey(March), ct).ConfigureAwait(false);
                Assert.True(
                    await content.RefreshAsync(s.Doc.DocumentId, sheet, new PeriodKey(March), s.WriterId, Now, ct).ConfigureAwait(false));
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the jobs of the whole document, not of March only: a process that stops stores the recalculation of any month it leaves, and
    /// that row would be taken for one of the change that is lost later.
    /// </summary>
    private protected static async Task UntilNothingIsOpenAsync(Scenario s)
    {
        var named = $"\"documentId\":{s.Doc.DocumentId},";
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            await using var db = s.Builder.CreateContext();
            var jobs = await db.JobProgresses.AsNoTracking()
                .Where(j => j.DocumentId == s.Doc.DocumentId && (j.State == "Queued" || j.State == "Running"))
                .Select(j => j.JobId).ToListAsync().ConfigureAwait(false);
            var rows = await db.RecalcOutbox.AsNoTracking()
                .Where(o => o.DispatchedAt == null && o.PayloadJson.Contains(named))
                .Select(o => o.DedupKey).ToListAsync().ConfigureAwait(false);
            if (jobs.Count == 0 && rows.Count == 0)
            {
                return;
            }

            Assert.True(
                DateTime.UtcNow < deadline, $"Still open after 3 minutes. Jobs: {string.Join("; ", jobs)}. Waiting: {string.Join("; ", rows)}");
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A process that stops with open jobs reopens every intent closed since the oldest of them, also of work that is done: the intents of this document come
    /// back as soon as another test has left a job open. What was done is done, so they are closed again before the change that will be lost.
    /// </summary>
    private protected static async Task CloseWhatIsDoneAsync(Scenario s)
    {
        var named = $"\"documentId\":{s.Doc.DocumentId},";
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.RecalcOutbox SET DispatchedAt = SYSUTCDATETIME(), ClaimedUntil = NULL WHERE DispatchedAt IS NULL AND CHARINDEX({named}, PayloadJson) > 0")
            .ConfigureAwait(false);
    }

    /// <summary>An open recalculation of nobody, older than everything the test does, as a stopped host of another test leaves it.</summary>
    private protected static async Task<string> LeaveJobOfAnotherTestAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var left = new JobProgress($"left-{Guid.NewGuid():N}", typeof(IRecalculationJob).FullName!, DateTime.UtcNow.AddMinutes(-5), null);
        db.JobProgresses.Add(left);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.JobProgresses.Where(j => j.JobId == left.JobId)
            .ExecuteUpdateAsync(j => j.SetProperty(x => x.InstanceId, JobProgressStore.CurrentInstanceId)).ConfigureAwait(false);
        return left.JobId;
    }

    /// <summary>A process saves 77 and queues the recalculation; the process ends before the job does.</summary>
    private protected async Task LoseTheJobAsync(Scenario s, ProcessEnd end)
    {
        var work = new StandingFormulas(s.Doc.DocumentId, Listens: end != ProcessEnd.NotListening);
        var late = end is ProcessEnd.StartedAfterTheSignal or ProcessEnd.StartedAfterTheSignalAndNotStored;
        var refused = end is ProcessEnd.StoppedAndNotStored or ProcessEnd.StartedAfterTheSignalAndNotStored;
        List<string> jobs;
        using (var app = Boot(services =>
               {
                   services.AddSingleton(work);
                   services.AddScoped<IFormulaRecalculationJob, StandingFormulaJob>();
                   if (refused)
                   {
                       services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(new StoringRefused()));
                   }

                   if (late)
                   {
                       // Services stop in the reverse order: this one after the signal to the running jobs, and before the scheduler.
                       var signal = services.Single(d => d.ImplementationType == typeof(RecurringScheduleService));
                       services.Insert(services.IndexOf(signal), ServiceDescriptor.Singleton<IHostedService, StartsWaitingJobsAtStop>());
                   }
               }))
        {
            if (late || end == ProcessEnd.StoppedWhileWaiting)
            {
                var quartz = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler().ConfigureAwait(false);
                await quartz.Standby().ConfigureAwait(false);
            }

            using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(false);
            _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 77m))).ConfigureAwait(false);
            if (!late && end != ProcessEnd.StoppedWhileWaiting)
            {
                await work.Started.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            }

            await using var db = s.Builder.CreateContext();
            jobs = await db.JobProgresses.AsNoTracking()
                .Where(j => j.DocumentId == s.Doc.DocumentId && (j.State == "Queued" || j.State == "Running"))
                .Select(j => j.JobId).ToListAsync().ConfigureAwait(false);
            Assert.NotEmpty(jobs);
            var named = $"\"documentId\":{s.Doc.DocumentId},";
            var waiting = await db.RecalcOutbox.AsNoTracking()
                .Where(o => o.DispatchedAt == null && o.PayloadJson.Contains(named)).ToListAsync().ConfigureAwait(false);
            Assert.True(
                waiting.Count == 0,
                $"The jobs {string.Join("; ", jobs)} are queued, so nothing else of the document may wait: "
                + string.Join("; ", waiting.Select(o => $"{o.Kind} {o.DedupKey} created {o.CreatedAt:HH:mm:ss.fff} available {o.AvailableAt:HH:mm:ss.fff} attempts {o.Attempts}")));
        }

        await using (var db = s.Builder.CreateContext())
        {
            var held = $"\"documentId\":{s.Doc.DocumentId},";
            var stored = await db.RecalcOutbox.AnyAsync(o => o.DispatchedAt == null && o.PayloadJson.Contains(held)).ConfigureAwait(false);
            Assert.True(
                end == ProcessEnd.Killed || stored == !refused,
                $"The stopped process has {(stored ? "stored" : "not stored")} the recalculation it leaves.");

            // Without an intent only an open row tells the next process what is left. One that is closed is lost for it.
            var states = await db.JobProgresses.AsNoTracking()
                .Where(j => jobs.Contains(j.JobId)).Select(j => j.State).ToListAsync().ConfigureAwait(false);
            Assert.True(
                states.TrueForAll(state => state != "Failed" && !(refused && state == "Cancelled")),
                $"{end}: the stopped process leaves its jobs as {string.Join(", ", states)}.");

            // All hosts of a test run are one process, so the rows get the identifier of another one: the process that is gone.
            var gone = JobProgressStore.InstanceIdOf(JobProgressStore.CurrentHostName, JobProgressStore.CurrentRole, Guid.NewGuid());
            await db.JobProgresses.Where(j => jobs.Contains(j.JobId))
                .ExecuteUpdateAsync(j => j.SetProperty(x => x.InstanceId, gone)).ConfigureAwait(false);
            if (end == ProcessEnd.Killed)
            {
                // What the orderly end of the test host wrote, a killed process does not write.
                var named = $"\"documentId\":{s.Doc.DocumentId},";
                await db.JobProgresses.Where(j => jobs.Contains(j.JobId))
                    .ExecuteUpdateAsync(j => j.SetProperty(x => x.State, "Running")).ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE itg.RecalcOutbox SET DispatchedAt = SYSUTCDATETIME(), ClaimedUntil = NULL WHERE DispatchedAt IS NULL AND CHARINDEX({named}, PayloadJson) > 0")
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>Refuses the first command by which a stopping process stores its recalculations.</summary>
    private protected sealed class StoringRefused : DbCommandInterceptor
    {
        /// <inheritdoc />
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => command.CommandText.Contains("UPDATE itg.RecalcOutbox SET AvailableAt = @available", StringComparison.Ordinal)
                ? throw new TimeoutException("The database does not answer in time.")
                : ValueTask.FromResult(result);
    }

    /// <summary>What the formula job of the ending process does.</summary>
    /// <param name="DocumentId">The document whose job stands. The base is shared: a job left there by another document is calculated as usual.</param>
    /// <param name="Listens">It ends when it is told to.</param>
    private protected sealed record StandingFormulas(long DocumentId, bool Listens)
    {
        /// <summary>The job runs.</summary>
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A formula job that calculates nothing until it is cancelled.</summary>
    private protected sealed class StandingFormulaJob(StandingFormulas work, IServiceProvider services) : IFormulaRecalculationJob
    {
        /// <summary>Longer than a host may take to stop, and not for ever: the job must not outlive the run of the tests.</summary>
        private static readonly TimeSpan Longest = TimeSpan.FromSeconds(75);

        /// <inheritdoc />
        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            var text = payload as string ?? JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
            if (JsonSerializer.Deserialize<FormulaRecalculationRequest>(text, System.Text.Json.JsonSerializerOptions.Web)?.DocumentId is { } other
                && other != 0 && other != work.DocumentId)
            {
                await ActivatorUtilities.CreateInstance<FormulaRecalculationJob>(services).ExecuteAsync(payload, progress, ct).ConfigureAwait(false);
                return;
            }

            work.Started.TrySetResult();
            await Task.Delay(Longest, work.Listens ? ct : CancellationToken.None).ConfigureAwait(false);
            throw new TimeoutException("Nobody has stopped the job.");
        }
    }

    /// <summary>Lets the waiting jobs start while the host stops, and gives them the time to.</summary>
    private protected sealed class StartsWaitingJobsAtStop(ISchedulerFactory quartz, StandingFormulas work) : IHostedService
    {
        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            var scheduler = await quartz.GetScheduler(cancellationToken).ConfigureAwait(false);
            await scheduler.Start(cancellationToken).ConfigureAwait(false);
            _ = await Task.WhenAny(work.Started.Task, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken)).ConfigureAwait(false);
        }
    }
}
