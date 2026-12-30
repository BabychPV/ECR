using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <content>What fails between the trigger of a job and its start (F372).</content>
public sealed partial class QuartzJobAdapter
{
    /// <summary>
    /// The trigger has fired and is gone, and the job did not start: without a new one it would say that it waits until the service restarts, or be lost.
    /// A database that is away uses up no attempt, however long it takes; anything else is a failed attempt like one of the job itself.
    /// </summary>
    /// <param name="context">The run that did not start.</param>
    /// <param name="ex">Why.</param>
    /// <returns><c>false</c> - nothing to do here: the service stops, or it is a schedule, which has its next time.</returns>
    private async Task<bool> ComesBackAsync(IJobExecutionContext context, Exception ex)
    {
        if (ex is JobExecutionException || QuartzJobScheduler.IsStopping(context.Scheduler) || QuartzJobScheduler.IsRecurring(context.JobDetail))
        {
            return false;
        }

        var jobId = context.JobDetail.Key.Name;
        var typeName = context.JobDetail.JobDataMap.GetString(QuartzJobScheduler.JobCodeKey) ?? "—";

        // A scope of its own: what the failed one has not saved must not be saved with the state.
        await using var scope = services.CreateAsyncScope();
        var progress = scope.ServiceProvider.GetService<IJobProgressStore>();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var correlationId = CorrelationOf(context);
        var attempt = CurrentAttempt(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            // A person has cancelled it in this moment, and leaves the state to whoever runs it.
            await MarkReadersOfNotDoneAsync(jobId, typeName, PayloadOf(context)).ConfigureAwait(false);
            await WriteProgressAsync(jobId, () => FinishAsync(progress, jobId, CancelledState, null, clock, CancellationToken.None)).ConfigureAwait(false);
            await RunIsOverAsync(jobId).ConfigureAwait(false);
            await context.Scheduler.DeleteJob(context.JobDetail.Key, CancellationToken.None).ConfigureAwait(false);
            QuartzPayloadMerges.Forget(jobId);
            QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
            return true;
        }

        if (MaterializeCollectedDataJob.IsDatabaseAway(ex))
        {
            LogNotStartedDatabaseAway(logger, jobId, typeName, RetryBaseDelay, ex);
            await ScheduleDeferredAsync(context, correlationId, RetryBaseDelay, DeferredSince(context)).ConfigureAwait(false);
            QuartzPayloadMerges.Reopen(jobId);
            return true;
        }

        if (JobRetryPolicy.ShouldRetry(attempt, ex))
        {
            LogJobRetrying(logger, jobId, typeName, ex);
            await ScheduleRetryAsync(context, attempt, correlationId, progress, clock, ex).ConfigureAwait(false);
            QuartzPayloadMerges.Reopen(jobId);
            return true;
        }

        LogJobFailed(logger, jobId, typeName, ex);
        await MarkReadersOfNotDoneAsync(jobId, typeName, PayloadOf(context)).ConfigureAwait(false);
        await FailedAsync(
                scope.ServiceProvider,
                jobId,
                () => FinishAsync(
                    progress, jobId, "Failed", JobRetryPolicy.FailureText(ex, correlationId), clock, CancellationToken.None,
                    JobRetryPolicy.ErrorCodeOf(ex), JobRetryPolicy.FailureDetails(ex)))
            .ConfigureAwait(false);
        Observability.InfrastructureMetrics.RecordJobFailed(typeName, "error");
        QuartzPayloadMerges.MarkFailed(jobId);
        QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
        return false;
    }

    private static string? PayloadOf(IJobExecutionContext context)
        => QuartzPayloadMerges.Peek(context.JobDetail.Key.Name) ?? context.JobDetail.JobDataMap.GetString(QuartzJobScheduler.PayloadKey);

    /// <summary>
    /// The stored row of a job goes when its run is over, not when it starts (F372): a process that ends in between leaves it, and the next one queues the
    /// job again. This one is for a job that is done or cancelled: a row that cannot be deleted is found by the next recovery, which sees that the job is
    /// over. The row of a failed one goes together with its state (<see cref="FailedAsync"/>).
    /// </summary>
    /// <remarks>
    /// Two known limits. A process that ends in the pause before a repeated attempt counts as one that ended while the job ran. A job a person cancels in
    /// the moment the service stops may stay stored, and the next start queues it again.
    /// </remarks>
    /// <param name="jobId">The job.</param>
    private Task RunIsOverAsync(string jobId)
        => WriteProgressAsync(
            jobId,
            async () =>
            {
                await using var scope = services.CreateAsyncScope();
                await ForgetDelayedAsync(scope.ServiceProvider, jobId).ConfigureAwait(false);
            });

    /// <summary>The job has failed for good: its state, and the end of its stored row with it (<see cref="QuartzDelayedJobStore.FailedAsync"/>).</summary>
    /// <param name="provider">The services <paramref name="fail"/> writes with.</param>
    /// <param name="jobId">The job.</param>
    /// <param name="fail">Writes the state.</param>
    private Task FailedAsync(IServiceProvider provider, string jobId, Func<Task> fail)
        => WriteProgressAsync(
            jobId,
            () => provider.GetService<QuartzDelayedJobStore>() is { } delayed ? delayed.FailedAsync(jobId, fail) : fail());

    /// <summary>
    /// F372: another server took this one for gone, because the database was away here for so long, and has queued the job again. Then the state of the job
    /// is no longer for this process to write. A row that is only closed is opened again.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="typeName">Its type.</param>
    /// <returns><c>true</c> - another server has it.</returns>
    private async Task<bool> IsTakenAsync(string jobId, string? typeName)
    {
        if (!QuartzDelayedJobStore.IsTracked(jobId))
        {
            return false;
        }

        await using var scope = services.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<QuartzDelayedJobStore>() is not { } delayed)
        {
            return false;
        }

        var hold = await delayed
            .KeepAsync(jobId, Persistence.JobProgressStore.CurrentInstanceId, scope.ServiceProvider.GetRequiredService<IClock>().UtcNow, CancellationToken.None)
            .ConfigureAwait(false);
        if (hold == StoredJobHold.OpenedAgain)
        {
            LogOpenedAgain(logger, jobId, typeName ?? "—");
        }

        return hold == StoredJobHold.Taken;
    }

    /// <summary>
    /// A run that has failed, or waits for something, is not tried again here when another server has the job. A database that does not answer now says
    /// nothing about it: then everything goes on as usual.
    /// </summary>
    /// <param name="context">The run.</param>
    /// <param name="jobId">The job.</param>
    /// <param name="typeName">Its type.</param>
    /// <returns><c>true</c> - nothing is left to do here.</returns>
    private async Task<bool> IsLeftToAnotherAsync(IJobExecutionContext context, string jobId, string? typeName)
    {
        try
        {
            if (!await IsTakenAsync(jobId, typeName).ConfigureAwait(false))
            {
                return false;
            }
        }
#pragma warning disable CA1031 // Only a question: its failure must not take the place of the failure of the job.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogHeartbeatFailed(logger, jobId, ex);
            return false;
        }

        LogTaken(logger, jobId, typeName ?? "—");
        await QuartzJobScheduler.RequeueDirtyBeforeFinishAsync(context.Scheduler, jobId).ConfigureAwait(false);
        await RunIsOverAsync(jobId).ConfigureAwait(false);
        await context.Scheduler.DeleteJob(context.JobDetail.Key, CancellationToken.None).ConfigureAwait(false);
        QuartzPayloadMerges.Forget(jobId);
        QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({TypeName}) was closed as one of a process that is gone, but it runs here. Its row is open again.")]
    private static partial void LogOpenedAgain(ILogger logger, string jobId, string typeName);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({TypeName}): the database was away here for so long that another server has queued the job again. This run is over, and its result is not written into the list of jobs.")]
    private static partial void LogTaken(ILogger logger, string jobId, string typeName);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({TypeName}) did not start: the database does not answer. It tries again in {Delay}; no attempt is used up.")]
    private static partial void LogNotStartedDatabaseAway(ILogger logger, string jobId, string typeName, TimeSpan delay, Exception exception);
}
