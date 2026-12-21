using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal (E1): the dispatcher loop of <see cref="RecalcOutbox"/> — a cycle every <see cref="Interval"/>,
/// a purge of old dispatched intents every <see cref="PurgeInterval"/>.
/// </summary>
/// <remarks>
/// ⚠ Runs in the Api process in BOTH queue modes (the pool child removes the Api background services): it reads SQL, not the
/// Quartz RAM store, and enqueues through the <c>IBackgroundJobScheduler</c> of the current mode. Several Api nodes are safe:
/// the claim skips rows another node holds (<c>READPAST</c>). Bound of the normal path: the caller's fast path right after
/// the commit; if that fails, this cycle after <see cref="RecalcOutbox.FastPathGrace"/> plus the backoff.
/// </remarks>
public sealed partial class RecalcOutboxService(IServiceScopeFactory scopes, ILogger<RecalcOutboxService> logger) : BackgroundService
{
    /// <summary>Pause between dispatcher cycles.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>Pause between purges.</summary>
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextPurge = DateTime.UtcNow + PurgeInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
                int dispatched;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    dispatched = await scope.ServiceProvider.GetRequiredService<RecalcOutbox>()
                        .DispatchOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                while (dispatched == RecalcOutbox.BatchSize && !stoppingToken.IsCancellationRequested);

                if (DateTime.UtcNow >= nextPurge)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<RecalcOutbox>().PurgeAsync(stoppingToken).ConfigureAwait(false);
                    nextPurge = DateTime.UtcNow + PurgeInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The next cycle retries; the service never dies of a database failure.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCycleFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recalculation outbox cycle failed; retry in 5 seconds.")]
    private static partial void LogCycleFailed(ILogger logger, Exception ex);
}
