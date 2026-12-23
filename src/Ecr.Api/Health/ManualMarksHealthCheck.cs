using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Check <c>manualmarks</c>: manual values over formulas whose mark could not be moved to the month of the value at the start
/// (<see cref="OverrideMarkOwnerRepair"/>). No recalculation runs until they are moved (<see cref="IManualMarkProtection"/>).
/// </summary>
/// <remarks>
/// ⛔ Only <c>Degraded</c>: data entry works. ⚠ No command unless the start has failed; then one read tells whether anything is
/// still waiting (a worker may have done it meanwhile). The page is open to anonymous callers, so it carries the number only;
/// which marks - in the log of the service and in the script the text names.
/// </remarks>
public sealed class ManualMarksHealthCheck(
    OverrideMarkRepairStatus status, EcrDbContext db, IUiStringCatalog catalog, ICurrentUser currentUser) : IHealthCheck
{
    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        int? waiting = 0;
        if (status.Failed)
        {
            try
            {
                waiting = await new OverrideMarkOwnerRepair(db).CountWaitingAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (System.Data.Common.DbException)
            {
                waiting = null;
            }
        }

        if (waiting == 0)
        {
            status.Set(null);
            return HealthCheckResult.Healthy(await Text(
                "health.manualmarks.ok", "Every manual value over a formula is protected from the recalculation.", null, cancellationToken)
                .ConfigureAwait(false));
        }

        var count = waiting?.ToString(CultureInfo.InvariantCulture) ?? "?";
        return HealthCheckResult.Degraded(
            await Text(
                "health.manualmarks.failed",
                "Manual values over formulas are not protected yet: {count}. No recalculation runs until they are, or it would "
                + "overwrite them. See the service log for the cell list and the cause; once the cause is removed, the next "
                + "recalculation protects them by itself. Run tools/diagnostics/override-marks-lost-values.sql to see what is left.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["count"] = count },
                cancellationToken).ConfigureAwait(false),
            data: new Dictionary<string, object>(StringComparer.Ordinal) { ["waiting"] = count });
    }

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);
}
