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
        await WriteProgressAsync(
                jobId,
                () => FinishAsync(
                    progress, jobId, "Failed", JobRetryPolicy.FailureText(ex, correlationId), clock, CancellationToken.None,
                    JobRetryPolicy.ErrorCodeOf(ex), JobRetryPolicy.FailureDetails(ex)))
            .ConfigureAwait(false);
        await RunIsOverAsync(jobId).ConfigureAwait(false);
        QuartzPayloadMerges.MarkFailed(jobId);
        QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
        return false;
    }

    private static string? PayloadOf(IJobExecutionContext context)
        => QuartzPayloadMerges.Peek(context.JobDetail.Key.Name) ?? context.JobDetail.JobDataMap.GetString(QuartzJobScheduler.PayloadKey);

    /// <summary>
    /// The stored row of a job goes when its run is over, not when it starts (F372): a process that ends in between leaves it, and the next one queues the
    /// job again. A row that cannot be deleted does not change how the job has ended: the next recovery sees that it is over.
    /// </summary>
    /// <param name="jobId">The job.</param>
    private Task RunIsOverAsync(string jobId)
        => WriteProgressAsync(
            jobId,
            async () =>
            {
                await using var scope = services.CreateAsyncScope();
                await ForgetDelayedAsync(scope.ServiceProvider, jobId).ConfigureAwait(false);
            });

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({TypeName}) did not start: the database does not answer. It tries again in {Delay}; no attempt is used up.")]
    private static partial void LogNotStartedDatabaseAway(ILogger logger, string jobId, string typeName, TimeSpan delay, Exception exception);
}
