using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Check <c>registryuses</c>: published versions whose registries could not be read (<see cref="RegistryUseCompletionBackfill"/>). A change
/// of such a registry leaves their months without the mark "out of date".
/// </summary>
/// <remarks>
/// ⛔ Only <c>Degraded</c>: everything else works. The page is open to anonymous callers, so it carries the number only; which versions and
/// why - in the log of every start.
/// </remarks>
public sealed class RegistryUsesHealthCheck(EcrDbContext db, IUiStringCatalog catalog, ICurrentUser currentUser) : IHealthCheck
{
    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        int? unread;
        try
        {
            unread = await RegistryUseCompletionBackfill.CountUnreadAsync(db, cancellationToken).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException)
        {
            unread = null;
        }

        if (unread == 0)
        {
            return HealthCheckResult.Healthy(await HealthCatalogText.ResolveAsync(
                catalog, currentUser, "health.registryuses.ok",
                "No published version is known whose registries could not be read.", null, cancellationToken).ConfigureAwait(false));
        }

        var count = unread?.ToString(CultureInfo.InvariantCulture) ?? "?";
        return HealthCheckResult.Degraded(
            await HealthCatalogText.ResolveAsync(
                catalog, currentUser, "health.registryuses.unread",
                "Published versions whose registries could not be read: {count}. If such a registry changes, their months are not marked out of "
                + "date: recalculate their documents by hand after the change, or publish a new version of the template or methodology. The "
                + "service log names the versions and the reason at every start.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["count"] = count },
                cancellationToken).ConfigureAwait(false),
            data: new Dictionary<string, object>(StringComparer.Ordinal) { ["unread"] = count });
    }
}
