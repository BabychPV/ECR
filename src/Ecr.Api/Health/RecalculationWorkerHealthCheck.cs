using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// The <c>worker</c> check: whether the recalculation has an executor when the Api handed it
/// to the <c>EcrWorker</c> pool (<c>Jobs:Recalculation:Executor = Worker</c>, I2-2).
/// </summary>
/// <remarks>
/// ⛔ With <c>Worker</c> the Api does NOT take the recalculation lane (<see cref="JobLaneMap.ApiLanes"/>):
/// without a live service the jobs stay <c>Queued</c> forever, and from outside this is "calculating
/// for a very long time". The mode is written by <c>deploy-ecr.ps1</c> only together with the service, but the service
/// can be disabled or removed later (runbook §10) — so the check looks at
/// FACTS, not at config:
/// <list type="number">
/// <item>the <c>EcrWorker</c> service is not on this server or its startup type is
/// <c>Disabled</c> — yellow at once, even before the first job;</item>
/// <item>the recalculation lane has jobs waiting longer than <see cref="StallAfter"/>,
/// and no job of this lane holds a live lease — yellow: the service exists but
/// is not working (stopped, crashing, no connection string).</item>
/// </list>
/// ⚠ Why not "heartbeat of <c>wrk</c> rows": the child worker writes to <c>itg.JobProgress</c>
/// only during a job. Idle without any job and a dead service look the same
/// in the database, so such a check would turn yellow on every quiet server — monitoring
/// that glows yellow all the time teaches people to ignore it (see <see cref="JobsHealthCheck"/>).
/// A queue stall does not trigger at idle, and when there is work it always triggers.
/// <para>
/// ⛔ Only <c>Degraded</c>, never <c>Unhealthy</c>: the check has the <c>ready</c> tag,
/// and a 503 would pull from the load balancer an Api that serves data entry because of
/// the state of background recalculation — the same principle as in <see cref="JobsHealthCheck"/>.
/// </para>
/// </remarks>
public sealed class RecalculationWorkerHealthCheck(
    IConfiguration configuration,
    IRecalculationWorkerProbe probe,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    IHostEnvironment environment,
    HealthResultCache? cache = null) : IHealthCheck
{
    /// <summary>How long a recalculation job may wait before the queue is considered stuck.</summary>
    /// <remarks>
    /// The worker picks a job up within seconds; five minutes — with margin for a service
    /// restart (<c>DelayedAutoStart</c>) and the supervisor's back-off after a child failure.
    /// </remarks>
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        // ⛔ P1-03 (AUDIT-2026-10-09b): two `COUNT(*)` on `itg.JobProgress` and a service poll on
        // every anonymous `/health/ready` probe — the same cache as in `JobsHealthCheck`.
        if (cache is null)
        {
            return await ComputeAsync(cancellationToken).ConfigureAwait(false);
        }

        var language = await catalog.ResolveLanguageAsync(currentUser.Language, cancellationToken).ConfigureAwait(false);
        return await cache.GetOrAddAsync($"ready:worker:{language}", ComputeAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HealthCheckResult> ComputeAsync(CancellationToken cancellationToken)
    {
        var mode = DbBackgroundJobScheduler.ReadMode(configuration);
        var executor = JobLaneMap.ReadExecutor(configuration);
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["queueMode"] = mode.ToString(),
            ["executor"] = executor.ToString(),
        };

        // ⚠ PERF-12: in Production Quartz is only for small installations; yellow, so that it is visible not only in the startup log
        // (`EcrConfigurationValidation.QuartzInProductionWarning`). Degraded, not Unhealthy: see ⛔ above.
        if (mode == JobQueueMode.Quartz && environment.IsProduction())
        {
            var quartz = await Text(
                "health.worker.quartzInProduction",
                "Production runs recalculation inside the application process (Jobs:Queue:Mode = Quartz): it shares CPU "
                + "with HTTP requests, jobs are lost on restart and the month chain, fan-out cap and claim-time document "
                + "exclusion do not apply. Use Jobs:Queue:Mode = Database with the EcrWorker service; keep Quartz for "
                + "development and small installations only.",
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(quartz, data: data);
        }

        // In Quartz mode Executor changes nothing: the recalculation runs in the Api.
        if (mode != JobQueueMode.Database || executor != RecalculationExecutor.Worker)
        {
            var inProcess = await Text(
                "health.worker.inProcess", "Recalculation runs in the application process.", cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(inProcess, data);
        }

        var service = probe.ReadServiceState();
        data["workerService"] = service.ToString();

        if (service == WorkerServiceState.Missing)
        {
            var missing = await Text(
                "health.worker.serviceMissing",
                "Recalculation is assigned to the EcrWorker service (Jobs:Recalculation:Executor = Worker), "
                + "but the service is not installed on this server: recalculation jobs will wait with no one to run them. "
                + "Install it (WORKER_ENABLED=1) or switch the executor to InProcess.",
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(missing, data: data);
        }

        if (service == WorkerServiceState.Disabled)
        {
            var disabled = await Text(
                "health.worker.serviceDisabled",
                "Recalculation is assigned to the EcrWorker service (Jobs:Recalculation:Executor = Worker), "
                + "but the service is disabled: recalculation jobs will wait with no one to run them. "
                + "Enable the service or switch the executor to InProcess.",
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(disabled, data: data);
        }

        RecalculationQueueState queue;
        try
        {
            queue = await probe.ReadQueueAsync(StallAfter, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A read failure is yellow with the reason in the journal, not an exception: otherwise 503 (see ⛔ above).
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            var unavailable = await Text(
                "health.worker.queueUnavailable", "The recalculation queue could not be read.", cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Degraded(unavailable, ex, data);
        }

        data["stalledJobs"] = queue.Stalled;
        data["liveLeases"] = queue.LiveLeases;

        if (queue.Stalled > 0 && queue.LiveLeases == 0)
        {
            var stalled = await Text(
                    "health.worker.stalled",
                    "No recalculation worker is taking jobs: {count} job(s) have been waiting longer than {minutes} min. "
                    + "Check the EcrWorker service.",
                    cancellationToken,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["count"] = queue.Stalled.ToString(CultureInfo.InvariantCulture),
                        ["minutes"] = ((int)StallAfter.TotalMinutes).ToString(CultureInfo.InvariantCulture),
                    })
                .ConfigureAwait(false);
            return HealthCheckResult.Degraded(stalled, data: data);
        }

        var running = await Text(
            "health.worker.running", "Recalculation runs in the EcrWorker pool.", cancellationToken)
            .ConfigureAwait(false);
        return HealthCheckResult.Healthy(running, data);
    }

    private Task<string> Text(
        string key, string fallback, CancellationToken ct, IReadOnlyDictionary<string, string>? parameters = null)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);
}
