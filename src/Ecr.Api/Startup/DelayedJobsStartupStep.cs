using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;

namespace Ecr.Api.Startup;

/// <summary>
/// D-582: the postponed jobs of a process that is gone (a recalculation after an edit, the links of a source) go back into the queue.
/// </summary>
/// <remarks>
/// F347: never stops the start. When the database does not answer for long, EF gives up with its own <c>RetryLimitExceededException</c>, not with a
/// <c>SqlException</c>; only the second was caught, so the whole application stopped. What could not be put back stays in
/// <c>itg.PendingDelayedJob</c>, and the next start takes it.
/// </remarks>
public static partial class DelayedJobsStartupStep
{
    /// <summary>Puts the jobs back; any failure is a warning in the log.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task RunAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<QuartzDelayedJobStore>() is not { } store
            || scope.ServiceProvider.GetService<IBackgroundJobScheduler>() is not { } scheduler)
        {
            return;
        }

        try
        {
            var recovered = await QuartzDelayedJobRecovery
                .RecoverAsync(store, scheduler, scope.ServiceProvider.GetRequiredService<IClock>(), logger, ct)
                .ConfigureAwait(false);
            if (recovered > 0)
            {
                LogRecovered(logger, recovered);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogNotRecovered(logger, ex.GetType().Name, (ex.InnerException ?? ex).Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: delayed enqueues lost by a restart, re-enqueued: {Count}.")]
    private static partial void LogRecovered(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Startup: delayed enqueues not recovered ({Reason}: {Error}); they stay stored, and the next startup takes them.")]
    private static partial void LogNotRecovered(ILogger logger, string reason, string error);
}
