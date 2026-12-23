using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Check <c>approvedcontent</c>: approved sheet months that hold no result bindings (R4) - the step after the update was forgotten,
/// or a year came back from the archive without a usable copy. A changed binding still reaches such a month.
/// </summary>
/// <remarks>
/// ⛔ Only <c>Degraded</c>: everything works, and what the months show now is right. ⚠ The page is open to anonymous callers, so the
/// answer is kept for <see cref="Lifetime"/> and carries the number only; which months - the script the text names.
/// </remarks>
public sealed class ApprovedContentHealthCheck(
    IApprovedContentStore content, IMemoryCache memory, IUiStringCatalog catalog, ICurrentUser currentUser) : IHealthCheck
{
    /// <summary>How long a count is kept; after the script the card turns green within this time.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private const string CacheKey = "health-approved-content-missing";

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!memory.TryGetValue(CacheKey, out int? missing))
        {
            try
            {
                missing = await content.CountMissingAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (System.Data.Common.DbException)
            {
                missing = null;
            }

            memory.Set(CacheKey, missing, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime, Size = 1 });
        }

        if (missing == 0)
        {
            return HealthCheckResult.Healthy(await Text(
                "health.approvedcontent.ok", "Every approved sheet keeps the result bindings it was approved with.", null, cancellationToken)
                .ConfigureAwait(false));
        }

        if (missing is null)
        {
            return HealthCheckResult.Degraded(await Text(
                "health.approvedcontent.unknown",
                "It could not be checked whether every approved sheet has its result bindings: the database did not answer.", null,
                cancellationToken).ConfigureAwait(false));
        }

        var count = missing.Value.ToString(CultureInfo.InvariantCulture);
        return HealthCheckResult.Degraded(
            await Text(
                "health.approvedcontent.missing",
                "Approved sheets without stored result bindings: {count}. If a binding is changed, their results change too. Run "
                + "tools/approved-content/Freeze-ApprovedBindings.sql: first with Mode=DryRun for the list, then with Mode=Apply.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["count"] = count },
                cancellationToken).ConfigureAwait(false),
            data: new Dictionary<string, object>(StringComparer.Ordinal) { ["missing"] = count });
    }

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);
}
