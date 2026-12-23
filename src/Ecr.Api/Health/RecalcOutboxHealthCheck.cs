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
/// Check <c>recalcoutbox</c>: recalculations stored with their change (<see cref="IRecalcOutbox"/>) that could not be queued for a
/// long time. People see it as "the recalculation waits" in their document and are told to call the administrator; this is where the
/// administrator sees it.
/// </summary>
/// <remarks>
/// <para>
/// "Long": the short retries are used up (<see cref="FailedAttempts"/>, about 3 minutes), or a due one was not taken for
/// <see cref="NotTaken"/> and NOTHING was dispatched in that time (the dispatcher does not run). A large methodology publish may wait in
/// line for longer than that; while the line moves, it is not reported.
/// </para>
/// <para>
/// ⛔ Only <c>Degraded</c>: data entry works and the system tries again by itself. The text carries numbers only; the cause of every
/// attempt is in the service log ("Recalculation intent ...").
/// </para>
/// </remarks>
public sealed class RecalcOutboxHealthCheck(
    EcrDbContext db, IClock clock, IUiStringCatalog catalog, ICurrentUser currentUser) : IHealthCheck
{
    /// <summary>Attempts after which only the 10 minute retries are left (<see cref="RecalcOutbox.BackoffAfter"/>).</summary>
    public const int FailedAttempts = 4;

    /// <summary>A due intent that was not taken while nothing else was dispatched for so long: the dispatcher does not run.</summary>
    public static readonly TimeSpan NotTaken = TimeSpan.FromMinutes(15);

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var overdue = now - NotTaken;
        Waiting? waiting;
        try
        {
            waiting = await db.RecalcOutbox.AsNoTracking()
                .Where(i => i.DispatchedAt == null && (i.Attempts >= FailedAttempts
                        || (i.AvailableAt <= overdue && !db.RecalcOutbox.Any(done => done.DispatchedAt > overdue))))
                .GroupBy(_ => 1)
                .Select(g => new Waiting(g.Count(), g.Min(i => i.CreatedAt)))
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException)
        {
            return HealthCheckResult.Degraded(await Text(
                "health.recalcoutbox.unknown",
                "It is not known whether recalculations are waiting: the database did not answer. See the card \"Database\" and the service log.",
                null, cancellationToken).ConfigureAwait(false));
        }

        if (waiting is null)
        {
            return HealthCheckResult.Healthy(await Text(
                "health.recalcoutbox.ok", "Every changed document was put in the recalculation queue.", null, cancellationToken)
                .ConfigureAwait(false));
        }

        var minutes = (int)Math.Max(0, (now - waiting.Since).TotalMinutes);
        return HealthCheckResult.Degraded(
            await Text(
                "health.recalcoutbox.waiting",
                "Recalculations that could not be put in the queue: {count}; the oldest has been waiting for {minutes} min. The changes "
                + "are saved, but the numbers of these documents may be old. The system keeps trying by itself. Find \"Recalculation "
                + "intent\" in the service log for the cause and remove it; nothing has to be started by hand.",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["count"] = waiting.Count.ToString(CultureInfo.InvariantCulture),
                    ["minutes"] = minutes.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken).ConfigureAwait(false),
            data: new Dictionary<string, object>(StringComparer.Ordinal) { ["waiting"] = waiting.Count, ["oldestMinutes"] = minutes });
    }

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    private sealed record Waiting(int Count, DateTime Since);
}
