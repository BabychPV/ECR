// src/Ecr.Infrastructure/Jobs/QuartzStopWithinLimit.cs
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The hosted service of Quartz whose stop ends with the limit of the host (<c>Jobs:ShutdownTimeoutSeconds</c>).
/// </summary>
/// <remarks>
/// <c>WaitForJobsToComplete</c> waits for the running jobs synchronously and does not look at the token of the stop: a job that does not
/// end by its cancellation (a statement SQL Server goes on with, a job that has started after the interrupt) held the service as long as it
/// ran. A job left behind here ends with the process, as the limit of the host has always meant; its open row is closed or taken over by
/// the next start, and the recalculations have been stored before (<c>RecurringScheduleService.StopAsync</c>).
/// </remarks>
/// <param name="quartz">The hosted service of Quartz.</param>
/// <param name="logger">Log.</param>
public sealed partial class QuartzStopWithinLimit(IHostedService quartz, ILogger<QuartzStopWithinLimit> logger) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => quartz.StartAsync(cancellationToken);

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Not on this thread: the wait of Quartz for its jobs blocks it.
        var stop = Task.Run(() => quartz.StopAsync(cancellationToken), CancellationToken.None);
        try
        {
            await stop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogJobsLeft(logger);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The service stops while a job still runs: it has not ended by its cancellation within Jobs:ShutdownTimeoutSeconds. The job ends with the process.")]
    private static partial void LogJobsLeft(ILogger logger);
}
