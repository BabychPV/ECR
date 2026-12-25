using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Quartz;
using Quartz.Impl.Matchers;

namespace Ecr.Api.Health;

/// <summary>
/// Background job state: whether the scheduler is alive and whether the schedules are standing still.
/// </summary>
/// <remarks>
/// A job that silently does not run and a job with nothing to do look
/// the same from outside — so the check looks at the scheduler and at the
/// registered triggers, not at the fact that "the assembly contains a job class".
///
/// ⛔ Before STAGE 7 this check returned <c>Degraded</c> with the text
/// "the scheduler will appear in Stage 5". Stage 5 was long closed, there were seven jobs,
/// they ran — yet <c>/health/ready</c> returned <c>Degraded</c> **always**.
/// This is worse than no check: monitoring that glows yellow
/// for years teaches people to ignore it, and real degradation goes unnoticed.
/// </remarks>
public sealed class JobsHealthCheck(
    ISchedulerFactory? factory,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    IJobProgressStore? progress = null,
    Domain.Abstractions.IClock? clock = null,
    HealthResultCache? cache = null) : IHealthCheck
{
    /// <summary>
    /// How long a job can hang without a heartbeat while cleanup should already have closed it,
    /// before the check says "cleanup is stuck" (U16).
    /// </summary>
    /// <remarks>
    /// ⚠ Жовтий — одразу, щойно є задача без биття довше за
    /// <see cref="IJobProgressStore.StaleAfter"/>: це штатне вікно до наступного
    /// проходу прибирання (раз на хвилину), і воно має бути видимим. Після
    /// цього запасу — той самий жовтий, але з текстом <c>health.jobs.staleUnswept</c>
    /// і <c>cleanupStalled = true</c>: прибирання не працює. Червоним (503 на
    /// <c>/health/ready</c>) зависле тло не робиться свідомо — див. коментар у
    /// перевірці. Шість проходів — з запасом на збій БД.
    /// </remarks>
    public static readonly TimeSpan UnsweptAfter = IJobProgressStore.StaleAfter + TimeSpan.FromMinutes(6);

    /// <summary>
    /// Window of the counter of jobs that exhausted the deferral ceiling (D-2 of review O1): a day —
    /// the yellow clears by itself the next day if there are no new such jobs.
    /// </summary>
    public static readonly TimeSpan DeferralExhaustedWindow = TimeSpan.FromDays(1);

    /// <summary>Window of the counter of recalculations that exceeded the PRD-13 budget: a day, as above.</summary>
    public static readonly TimeSpan RecalcOverBudgetWindow = TimeSpan.FromDays(1);

    /// <summary>
    /// Window for finding the last <c>NotificationJob</c> summary (CL-5): the job is hourly, a day is
    /// ample; an older summary says nothing about today's transport.
    /// </summary>
    public static readonly TimeSpan NotificationDigestWindow = TimeSpan.FromDays(1);

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken)
    {
        // ⛔ `/health/ready` is anonymous, while the check does ~254 logical reads per probe
        // (JobProgressStore.Count*). The result lives briefly (HealthResultCache.Ttl), so
        // a burst of probes does not hit the database; a state change is not hidden longer than the TTL.
        //
        // ⛔ L1-02: the key is the language normalized by the registry. The raw `Accept-Language`
        // in the key allowed bypassing the cache with any unique header.
        if (cache is null)
        {
            return await ComputeAsync(cancellationToken).ConfigureAwait(false);
        }

        var language = await catalog.ResolveLanguageAsync(currentUser.Language, cancellationToken).ConfigureAwait(false);
        return await cache.GetOrAddAsync($"ready:{language}", ComputeAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HealthCheckResult> ComputeAsync(CancellationToken cancellationToken)
    {
        // ⚠ The factory stays optional: in builds without Quartz
        // (for example, in container tests) the check must report that, rather than
        // fail with an exception and bring down the whole `/health/ready` (`Q-051`).
        if (factory is null)
        {
            var notRegistered = await Text(
                "health.jobs.notRegistered", "The scheduler is not registered in the container.",
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Unhealthy(notRegistered);
        }

        try
        {
            var scheduler = await factory.GetScheduler(cancellationToken).ConfigureAwait(false);

            if (!scheduler.IsStarted || scheduler.IsShutdown)
            {
                var stopped = await Text(
                    "health.jobs.stopped", "The scheduler is stopped: no background job will run.",
                    cancellationToken).ConfigureAwait(false);

                // ⛔ U7: only Degraded — the same principle as for the hung
                // jobs below: the background does not take the instance out of rotation. The check
                // has the `ready` tag, and Unhealthy would give `/health/ready` a 503 —
                // the load balancer would pull an API that is serving requests because of
                // the scheduler state. Severity is shown by the text
                // (`health.jobs.stopped`) and `schedulerStopped = true`.
                var data = Data(0, 0);
                data["schedulerStopped"] = true;
                return HealthCheckResult.Degraded(stopped, data: data);
            }

            var jobs = await scheduler
                .GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), cancellationToken)
                .ConfigureAwait(false);

            var triggers = await scheduler
                .GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup(), cancellationToken)
                .ConfigureAwait(false);

            // ⛔ A scheduler without a single schedule is precisely "silent because
            // nothing was set up", not "nothing to do": the routine
            // jobs (period states, partition reserve, search for orphaned rows)
            // must always be registered.
            if (triggers.Count == 0)
            {
                var noSchedules = await Text(
                    "health.jobs.noSchedules", "The scheduler is alive, but no schedule is registered.",
                    cancellationToken).ConfigureAwait(false);
                return HealthCheckResult.Degraded(noSchedules, data: Data(jobs.Count, 0));
            }

            // ⛔ U16: "the scheduler is alive" does not yet mean "jobs are not hanging".
            // Previously the check was green while `/jobs` showed jobs "running" for months
            // that had been abandoned by a process that vanished.
            if (progress is not null && clock is not null)
            {
                var now = clock.UtcNow;
                var stale = await progress.SummarizeStaleAsync(now, cancellationToken).ConfigureAwait(false);

                if (stale.Count > 0)
                {
                    var data = Data(jobs.Count, triggers.Count);
                    data["staleJobs"] = stale.Count;

                    var unswept = stale.OldestHeartbeatAt is not { } oldest || now - oldest > UnsweptAfter;
                    data["cleanupStalled"] = unswept;
                    var text = await Text(
                            unswept ? "health.jobs.staleUnswept" : "health.jobs.stale",
                            unswept
                                ? "Background jobs hang without a heartbeat and the cleanup does not close them: {count}."
                                : "Background jobs without a heartbeat, awaiting cleanup: {count}.",
                            cancellationToken,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["count"] = stale.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            })
                        .ConfigureAwait(false);

                    // ⛔ Only Degraded, even when cleanup is stuck. The check
                    // has the `ready` tag, and Unhealthy gives `/health/ready` a 503:
                    // the load balancer would pull a healthy API from rotation because of
                    // a hung BACKGROUND — and an identical state of the shared database would pull
                    // all instances together just the same (coordinator's decision). Severity
                    // is distinguished by the text and `cleanupStalled`, not by the response code.
                    return HealthCheckResult.Degraded(text, data: data);
                }

                // ⛔ D-2 of review O1: a job that exhausted the deferral ceiling is closed as Failed
                // quietly — an Error line in the journal and an envelope in /jobs. Without this yellow, a forever
                // busy document lock would be noticed only by uncomputed formulas.
                var exhausted = await progress
                    .CountFailedWithMessageKeyAsync(
                        Infrastructure.Jobs.JobDeferral.ExhaustedKey, now - DeferralExhaustedWindow, cancellationToken)
                    .ConfigureAwait(false);

                // The same limit with a reason of its own in the text: a save of the document that never ended.
                exhausted += await progress
                    .CountFailedWithMessageKeyAsync(
                        Infrastructure.Jobs.JobDeferral.SaveStillOpenKey, now - DeferralExhaustedWindow, cancellationToken)
                    .ConfigureAwait(false);

                if (exhausted > 0)
                {
                    var data = Data(jobs.Count, triggers.Count);
                    data["deferralExhausted"] = exhausted;
                    var text = await Text(
                            "health.jobs.deferralExhausted",
                            "Background jobs stopped on the deferral limit in the last 24 hours: {count}. See the job list for the held resource.",
                            cancellationToken,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["count"] = exhausted.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            })
                        .ConfigureAwait(false);

                    // Only Degraded — the same principle as for the hung jobs above.
                    return HealthCheckResult.Degraded(text, data: data);
                }

                // ⛔ PRD-13 (NFR-8.6.4): a recalculation that finished but exceeded the budget (by
                // default 600 s) is not a job error, so it is not in `Failed`. The trace is
                // an envelope in Message left by `RecalculationBudgetMonitor`. Without this the budget
                // is visible only to someone looking at a chart, not in the instance's readiness.
                var overBudget = await progress
                    .CountSucceededWithMessageKeyAsync(
                        Infrastructure.Jobs.RecalculationBudgetMonitor.OverBudgetKey, now - RecalcOverBudgetWindow,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (overBudget > 0)
                {
                    var data = Data(jobs.Count, triggers.Count);
                    data["recalcOverBudget"] = overBudget;
                    var text = await Text(
                            "health.jobs.recalcOverBudget",
                            "Recalculation jobs that ran over the time budget in the last 24 hours: {count}. See the job list for the duration.",
                            cancellationToken,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["count"] = overBudget.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            })
                        .ConfigureAwait(false);

                    // Only Degraded: a slow recalculation does not take the instance out of rotation.
                    return HealthCheckResult.Degraded(text, data: data);
                }

                // ⛔ CL-5: a failure summary without a transport was closed as `Succeeded` ("failures: N;
                // sent: 0"), and the card stayed green — a system that cannot notify anyone
                // looked the same as a system without failures (`D-125`). The same
                // rule as the `SucceededWithErrors` badge in `/jobs` (`JobCompletionWarning`),
                // only for the LAST summary: a configured transport clears the yellow with the next
                // hourly run.
                var digest = await progress
                    .LatestSucceededMessageWithKeyAsync(
                        JobCompletionWarning.NotificationDoneKey, now - NotificationDigestWindow, cancellationToken)
                    .ConfigureAwait(false);

                if (JobCompletionWarning.EffectiveStateOf("Succeeded", digest) is not null
                    && JobProgressMessageCodec.TryDecode(digest, out var envelope)
                    && envelope.Params is { } digestParams
                    && TryDigestFailures(digestParams, out var failures))
                {
                    // ⚠ Parsing is tolerant: the envelope in the DB is foreign input. A non-numeric `failures` must
                    // not bring /health/ready down with an exception (503), so the first NUMERIC parameter is taken.
                    var count = failures.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var data = Data(jobs.Count, triggers.Count);
                    data["notificationsUndelivered"] = failures;
                    var text = await Text(
                            "health.jobs.notificationsUndelivered",
                            "The last failure digest reached no one: {count} failures, 0 sent. Check the mail server settings, notification channels and alert recipients.",
                            cancellationToken,
                            new Dictionary<string, string>(StringComparer.Ordinal) { ["count"] = count })
                        .ConfigureAwait(false);

                    // Only Degraded: an undelivered notification does not take the instance out of rotation.
                    return HealthCheckResult.Degraded(text, data: data);
                }
            }

            var running = await Text("health.jobs.running", "The scheduler is running.", cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(running, data: Data(jobs.Count, triggers.Count));
        }
        catch (SchedulerException failure)
        {
            // ⚠ The exception goes to the journal, not into the response data: its text is written
            // by the writer only to the log, and the client gets just the fact (FR-6.11).
            var unavailable = await Text(
                "health.jobs.unavailable", "The scheduler is unavailable.", cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Unhealthy(unavailable, failure);
        }
    }

    private static bool TryDigestFailures(IReadOnlyDictionary<string, string> p, out int failures)
    {
        failures = 0;

        // The same order as in JobCompletionWarning.EffectiveStateOf: failures, then count.
        return (p.TryGetValue(JobCompletionWarning.FailuresParam, out var raw)
                && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out failures))
               || (p.TryGetValue("count", out raw)
                   && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out failures));
    }

    private Task<string> Text(
        string key, string fallback, CancellationToken ct, IReadOnlyDictionary<string, string>? parameters = null)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    private static Dictionary<string, object> Data(int jobs, int triggers)
        => new(StringComparer.Ordinal) { ["jobs"] = jobs, ["triggers"] = triggers };
}
