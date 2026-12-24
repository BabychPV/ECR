// src/Ecr.Api/Health/AirTypesHealthCheck.cs
using System.Globalization;
using Ecr.Api.Startup;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>Yellow while the deployment of the air permit types at the start has failed and waits to be repeated.</summary>
public sealed class AirTypesHealthCheck(
    AirTypeStartupStatus status, IUiStringCatalog catalog, ICurrentUser currentUser) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        var attempts = status.Attempts;
        if (attempts == 0)
        {
            return HealthCheckResult.Healthy(await HealthCatalogText.ResolveAsync(
                catalog, currentUser, "health.airtypes.ok", "No deployment of the air permit types is waiting to be repeated.",
                null, cancellationToken).ConfigureAwait(false));
        }

        var count = attempts.ToString(CultureInfo.InvariantCulture);
        return HealthCheckResult.Degraded(
            await HealthCatalogText.ResolveAsync(
                catalog, currentUser, "health.airtypes.failed",
                "The permit types for air emissions could not be deployed yet (attempts: {attempts}). The service repeats it "
                + "by itself, less often each time. If this stays for more than an hour, look for the cause in the service log "
                + "and restart the service.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["attempts"] = count },
                cancellationToken).ConfigureAwait(false),
            data: new Dictionary<string, object>(StringComparer.Ordinal) { ["attempts"] = count });
    }
}
