using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal (E1): the dispatcher loop of <see cref="RecalcOutbox"/> — a cycle every <see cref="IntervalKey"/> seconds,
/// a purge of old dispatched intents every <see cref="PurgeInterval"/>.
/// </summary>
/// <remarks>
/// ⚠ Runs in the Api process in BOTH queue modes (the pool child removes the Api background services): it reads SQL, not the
/// Quartz RAM store, and enqueues through the <c>IBackgroundJobScheduler</c> of the current mode. Several Api nodes are safe:
/// the claim skips rows another node holds (<c>READPAST</c>). Bound of the normal path: the caller's fast path right after
/// the commit; if that fails, this cycle after <see cref="RecalcOutbox.FastPathGrace"/> plus the backoff.
/// </remarks>
public sealed partial class RecalcOutboxService(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<RecalcOutboxService> logger) : BackgroundService
{
    /// <summary>Configuration key: seconds between two cycles.</summary>
    public const string IntervalKey = "Jobs:RecalcOutbox:IntervalSeconds";

    /// <summary>Configuration key: days a dispatched intent is kept, to be able to see what was queued and when.</summary>
    public const string RetentionKey = "Jobs:RecalcOutbox:RetentionDays";

    /// <summary>
    /// Default of <see cref="IntervalKey"/>. An idle cycle is one seek, so a short pause costs next to nothing; it is also the first
    /// delay after a failure, and a shorter pause would not retry any earlier.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>Pause between purges.</summary>
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = Setting(IntervalKey) is { } seconds ? TimeSpan.FromSeconds(seconds) : Interval;
        var retention = Setting(RetentionKey) is { } days ? TimeSpan.FromDays(days) : RecalcOutbox.Retention;
        var sincePurge = System.Diagnostics.Stopwatch.StartNew();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
                int dispatched;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    dispatched = await scope.ServiceProvider.GetRequiredService<RecalcOutbox>()
                        .DispatchOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                while (dispatched == RecalcOutbox.BatchSize && !stoppingToken.IsCancellationRequested);

                if (sincePurge.Elapsed >= PurgeInterval)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<RecalcOutbox>().PurgeAsync(retention, stoppingToken).ConfigureAwait(false);
                    sincePurge.Restart();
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
                LogCycleFailed(logger, interval.TotalSeconds, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recalculation outbox cycle failed; retry in {Seconds} seconds.")]
    private static partial void LogCycleFailed(ILogger logger, double seconds, Exception ex);

    /// <summary>A whole positive number; the start of the application refuses anything else (<c>EcrConfigurationValidation</c>).</summary>
    private int? Setting(string key)
        => int.TryParse(configuration[key], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
}
