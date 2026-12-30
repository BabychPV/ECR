using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Api.Startup;

/// <summary>Whether <see cref="LeftBehindJobsStartupStep"/> has to be repeated, and when.</summary>
public sealed class LeftBehindJobsStatus : StartupRetryStatus
{
    /// <summary>
    /// Jobs of another server are closed, but not queued yet: it may still come back (<see cref="QuartzDelayedJobStore.OtherServerSilence"/>). No failure,
    /// and every sweep looks again: none closes them a second time.
    /// </summary>
    public bool OthersWait { get; set; }
}

/// <summary>
/// What the previous process of this machine left behind: its jobs are closed (nobody does them any more), and those that were waiting for their time go
/// back into the queue (D-582). In this order: a job that waits is known to have lost its process by its closed row.
/// </summary>
/// <remarks>
/// F347: never stops the start. What was not done is repeated by the sweep of <see cref="RecurringScheduleService"/>, not only by the next start: the
/// service may run for weeks, and a document would wait for its recalculation all that time.
/// </remarks>
public static partial class LeftBehindJobsStartupStep
{
    /// <summary>Closes and queues again.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - not all of it is done.</returns>
    public static async Task<bool> RunAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        var done = await StartupStep.TryAsync(
                logger, "the jobs the previous process left behind", "They stay stored, and the service tries again by itself.",
                async () =>
                {
                    await using var scope = services.CreateAsyncScope();
                    await CloseAsync(scope.ServiceProvider, logger, ct).ConfigureAwait(false);
                    await QueueAgainAsync(scope.ServiceProvider, logger, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
        services.GetService<LeftBehindJobsStatus>()?.Set(!done, services.GetRequiredService<IClock>().UtcNow);
        return done;
    }

    /// <summary>Repeats what a start could not do, once its pause is over; nothing to do otherwise.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static Task RetryAsync(IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<LeftBehindJobsStatus>() is not { } status)
        {
            return Task.CompletedTask;
        }

        return status.Due(services.GetRequiredService<IClock>().UtcNow)
            ? RunAsync(services, services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(LeftBehindJobsStartupStep)), ct)
            : status is { OthersWait: true, Attempts: 0 } ? QueueClosedAsync(services, ct) : Task.CompletedTask;
    }

    /// <summary>
    /// The sweep of the service has closed jobs whose process is gone: those that waited for their time go back into the queue. Another server may have
    /// ended less than <see cref="IJobProgressStore.StaleAfter"/> before this one started, or it never comes back: at the start its jobs still looked alive.
    /// </summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task. A failure does not stop the sweep; <see cref="RetryAsync"/> repeats it.</returns>
    public static async Task QueueClosedAsync(IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        var logger = (services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger(typeof(LeftBehindJobsStartupStep));
        var done = await StartupStep.TryAsync(
                logger, "queueing the delayed jobs of a process that is gone", "They stay stored, and the service tries again by itself.",
                async () =>
                {
                    await using var scope = services.CreateAsyncScope();
                    await QueueAgainAsync(scope.ServiceProvider, logger, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
        if (!done)
        {
            services.GetService<LeftBehindJobsStatus>()?.Set(failed: true, services.GetRequiredService<IClock>().UtcNow);
        }
    }

    private static async Task CloseAsync(IServiceProvider scope, ILogger logger, CancellationToken ct)
    {
        if (scope.GetService<IJobProgressStore>() is not { } progress)
        {
            return;
        }

        var swept = await new AbandonedWorkSweeper(scope.GetRequiredService<EcrDbContext>(), progress, lost: scope.GetService<LostRecalculations>())
            .SweepAsync(
                StoredMessage.Encode("jobs.applicationRestarted"),
                scope.GetRequiredService<IClock>().UtcNow,
                purge: false,
                ct,
                (JobProgressStore.CurrentHostName, JobProgressStore.CurrentRole, JobProgressStore.CurrentInstanceId))
            .ConfigureAwait(false);
        if (swept.Any)
        {
            LogClosed(logger, swept.Jobs, swept.CollectionRuns, swept.MaintenanceRuns);
        }
    }

    private static async Task QueueAgainAsync(IServiceProvider scope, ILogger logger, CancellationToken ct)
    {
        if (scope.GetService<QuartzDelayedJobStore>() is not { } store || scope.GetService<IBackgroundJobScheduler>() is not { } scheduler)
        {
            return;
        }

        var recovered = await QuartzDelayedJobRecovery
            .RecoverAsync(store, scheduler, scope.GetRequiredService<IClock>(), logger, ct)
            .ConfigureAwait(false);
        if (scope.GetService<LeftBehindJobsStatus>() is { } status)
        {
            status.OthersWait = store.LeftForLater > 0;
        }

        if (recovered > 0)
        {
            LogRecovered(logger, recovered);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Startup: abandoned jobs marked Failed - {Count}; collection runs closed - {CollectionRuns}; maintenance runs closed - {MaintenanceRuns}.")]
    private static partial void LogClosed(ILogger logger, int count, int collectionRuns, int maintenanceRuns);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: delayed enqueues lost by a restart, re-enqueued: {Count}.")]
    private static partial void LogRecovered(ILogger logger, int count);
}
