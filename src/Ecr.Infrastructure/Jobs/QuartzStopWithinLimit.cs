// src/Ecr.Infrastructure/Jobs/QuartzStopWithinLimit.cs
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The hosted service of Quartz whose stop ends with the limit of the host (<c>Jobs:ShutdownTimeoutSeconds</c>).
/// </summary>
/// <remarks>
/// <c>WaitForJobsToComplete</c> waits for the running jobs synchronously and does not look at the token of the stop: a job that does not
/// end by its cancellation (a statement SQL Server goes on with) held the service as long as it ran. A job left behind here ends with the
/// process, as the limit of the host has always meant; its open row is closed or taken over by the next start, and the recalculations have
/// been stored before (<c>RecurringScheduleService.StopAsync</c>).
/// </remarks>
/// <param name="quartz">The hosted service of Quartz.</param>
/// <param name="schedulers">Names the jobs that are left behind.</param>
/// <param name="logger">Log.</param>
public sealed partial class QuartzStopWithinLimit(
    IHostedService quartz, ISchedulerFactory schedulers, ILogger<QuartzStopWithinLimit> logger) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => quartz.StartAsync(cancellationToken);

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Before the stop: the factory would make a new scheduler in place of one that is shut down.
        var scheduler = await FindSchedulerAsync().ConfigureAwait(false);

        // Not on this thread: the wait of Quartz for its jobs blocks it.
        var stop = Task.Run(() => quartz.StopAsync(cancellationToken), CancellationToken.None);
        try
        {
            await stop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = LogLateFaultAsync(stop);

            // The services before this one may have used the whole limit: then nothing of Quartz needs to run.
            var left = scheduler is null
                ? []
                : (await scheduler.GetCurrentlyExecutingJobs(CancellationToken.None).ConfigureAwait(false)).Select(j => j.JobDetail.Key.Name).ToArray();
            if (left.Length > 0)
            {
                LogJobsLeft(logger, string.Join(", ", left));
            }
        }
    }

    private async Task<IScheduler?> FindSchedulerAsync()
    {
        try
        {
            return await schedulers.GetScheduler(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Only the names for the log depend on it, the stop goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogStopFailed(logger, ex);
            return null;
        }
    }

    private async Task LogLateFaultAsync(Task stop)
    {
        try
        {
            await stop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The limit itself, not a fault.
        }
#pragma warning disable CA1031 // Nobody waits for the stop any more: the log is the only place where its fault is seen.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogStopFailed(logger, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The service stops while jobs still run: {JobIds}. They have not ended by their cancellation within Jobs:ShutdownTimeoutSeconds and end with the process. The next start does a recalculation again; any other job has to be started again if its result is needed.")]
    private static partial void LogJobsLeft(ILogger logger, string jobIds);

    [LoggerMessage(Level = LogLevel.Error, Message = "The stop of Quartz failed.")]
    private static partial void LogStopFailed(ILogger logger, Exception exception);
}
