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
/// The limit has a key of its own (<see cref="NightlyOverdueLimit.ConsistencyCheckHoursKey"/>): raising the one of the cleanup card
/// must not silence this card. A failed or interrupted run does not count as a check; one with findings (<c>Degraded</c>) does. A
/// database without any finished check is measured from the oldest maintenance record, so a new one is not yellow at once. Only
/// <c>Degraded</c>: data entry works.
/// </remarks>
public sealed class ConsistencyCheckHealthCheck(
    EcrDbContext db, IClock clock, IUiStringCatalog catalog, ICurrentUser currentUser, IConfiguration configuration,
    IJobWindowSettings? windows = null) : IHealthCheck
{
    /// <summary>Zone of the night window and of the second time in the text: the one of the server.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        DateTime? last;
        DateTime? since;
        try
        {
            // Records are written in the order of time, so both ends are read from the primary key and not from the whole journal.
            last = await db.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == ConsistencyCheckJob.Code && r.FinishedAt != null
                            && (r.Status == "Succeeded" || r.Status == "Degraded"))
                .OrderByDescending(r => r.Id)
                .Select(r => (DateTime?)r.StartedAt)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            since = last ?? await db.MaintenanceRuns.AsNoTracking()
                .OrderBy(r => r.Id)
                .Select(r => (DateTime?)r.StartedAt)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException)
        {
            return HealthCheckResult.Degraded(await Text(
                "health.consistency.unknown",
                "It is not known when the data consistency check last ran: the database did not answer. See the card \"Database\" and the service log.",
                null, cancellationToken).ConfigureAwait(false));
        }

        if (since is { } at && clock.UtcNow - at > NightlyOverdueLimit.Read(configuration, NightlyOverdueLimit.ConsistencyCheckHoursKey))
        {
            var night = await SupersededPurgeOptions.Read(configuration).WithLiveWindowAsync(windows, cancellationToken).ConfigureAwait(false);
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), Zone);
            return HealthCheckResult.Degraded(
                await Text(
                    "health.consistency.overdue",
                    "The data consistency check has not finished since {since} ({sinceLocal} server time). It starts by itself only at "
                    + "night: check that the service runs between {from} and {to} server time (Jobs, Schedules tab) and the job log "
                    + "(consistency-check). It can be started by hand at any time on the \"Consistency issues\" screen.",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["since"] = at.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
                        ["sinceLocal"] = local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        ["from"] = night.NightWindowStart.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                        ["to"] = night.NightWindowEnd.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                    },
                    cancellationToken).ConfigureAwait(false),
                data: new Dictionary<string, object>(StringComparer.Ordinal) { ["reason"] = "overdue", ["since"] = at });
        }

        if (last is not { } ran)
        {
            return HealthCheckResult.Healthy(await Text(
                "health.consistency.none",
                "No check has finished yet. The data consistency check starts by itself at night.",
                null, cancellationToken).ConfigureAwait(false));
        }

        return HealthCheckResult.Healthy(await Text(
            "health.consistency.last",
            "The data consistency check runs on schedule. The last finished check started {at} ({atLocal} server time).",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["at"] = ran.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
                ["atLocal"] = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(ran, DateTimeKind.Utc), Zone)
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            },
            cancellationToken).ConfigureAwait(false));
    }

    private Task<string> Text(string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);
}
