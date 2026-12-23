using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Check <c>consistency</c>: the data consistency check has not finished for too long. It starts by itself only at night, so a service
/// that is down every night never runs it; this is where a person sees that.
/// </summary>
/// <remarks>
/// The threshold is the one of the other nightly card (<see cref="SupersededPurgeOptions.NotDeletingAfter"/>): two nights, so an
/// ordinary night and the 25-hour one do not turn the card yellow. A failed or interrupted run does not count as a check; one with findings (<c>Degraded</c>) does. A database
/// without any finished check is measured from the oldest maintenance record, so a new one is not yellow at once. Only
/// <c>Degraded</c>: data entry works.
/// </remarks>
public sealed class ConsistencyCheckHealthCheck(
    EcrDbContext db, IClock clock, IUiStringCatalog catalog, ICurrentUser currentUser, IConfiguration configuration) : IHealthCheck
{
    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        DateTime? last;
        DateTime? since;
        try
        {
            last = await db.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == ConsistencyCheckJob.Code && r.FinishedAt != null
                            && (r.Status == "Succeeded" || r.Status == "Degraded"))
                .MaxAsync(r => (DateTime?)r.StartedAt, cancellationToken).ConfigureAwait(false);
            since = last ?? await db.MaintenanceRuns.AsNoTracking()
                .MinAsync(r => (DateTime?)r.StartedAt, cancellationToken).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException)
        {
            return HealthCheckResult.Degraded(await Text(
                "health.consistency.unknown",
                "It is not known when the data consistency check last ran: the database did not answer. See the card \"Database\" and the service log.",
                null, cancellationToken).ConfigureAwait(false));
        }

        if (since is { } at && clock.UtcNow - at > SupersededPurgeOptions.Read(configuration).NotDeletingAfter)
        {
            return HealthCheckResult.Degraded(
                await Text(
                    "health.consistency.overdue",
                    "The data consistency check has not finished since {since}. It starts by itself only at night: check that the service "
                    + "runs during the night window (Jobs, Schedules tab) and the job log (consistency-check). It can be started by hand at "
                    + "any time on the \"Consistency issues\" screen.",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["since"] = at.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
                    },
                    cancellationToken).ConfigureAwait(false),
                data: new Dictionary<string, object>(StringComparer.Ordinal) { ["reason"] = "overdue", ["since"] = at });
        }

        return HealthCheckResult.Healthy(await Text(
            "health.consistency.ok", "The data consistency check runs on schedule.", null, cancellationToken).ConfigureAwait(false));
    }

    private Task<string> Text(string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);
}
