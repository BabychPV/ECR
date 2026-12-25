using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The stop of the service waits for the running jobs, for a limited time. They were told to stop before (<see cref="QuartzJobScheduler.InterruptAllAsync"/>).
/// </summary>
/// <remarks>
/// A job that has not ended by then is left as it is and ends with the process: its row stays open, and the next start takes the recalculation up from
/// what the stop has stored (<see cref="LostRecalculations"/>), or from that row.
/// </remarks>
/// <param name="schedulerFactory">The scheduler of this process.</param>
/// <param name="host">How long the whole stop may take.</param>
/// <param name="logger">Log.</param>
internal sealed partial class RunningJobsWait(
    ISchedulerFactory schedulerFactory, IOptions<HostOptions> host, ILogger<RunningJobsWait> logger) : IHostedService
{
    /// <summary>The share of the time of the stop that jobs may take: the rest is for the services that stop after them.</summary>
    private const double ShareOfStop = 0.75;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(host.Value.ShutdownTimeout * ShareOfStop);
        string[] running = [];
        try
        {
            var scheduler = await schedulerFactory.GetScheduler(limit.Token).ConfigureAwait(false);
            while (!scheduler.IsShutdown)
            {
                running = [.. (await scheduler.GetCurrentlyExecutingJobs(limit.Token).ConfigureAwait(false)).Select(j => j.JobDetail.Key.Name)];
                if (running.Length == 0)
                {
                    return;
                }

                await Task.Delay(Poll, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            LogStillRunning(logger, running.Length, string.Join(", ", running));
        }
#pragma warning disable CA1031 // The stop goes on whatever the scheduler answers.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogWaitFailed(logger, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The service stops although {Count} jobs have not ended: {JobIds}. The next start takes their recalculations up again.")]
    private static partial void LogStillRunning(ILogger logger, int count, string jobIds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not wait for the running jobs; the service stops without them.")]
    private static partial void LogWaitFailed(ILogger logger, Exception exception);
}
