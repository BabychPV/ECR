using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Size of <c>ext.RawDataPoint</c> against the R2 review threshold (≥ 20 M rows ≈ 8 GB;
/// <c>docs/build/perf/R2-rawdatapoint-plan.md</c>) for the <c>db</c> card.
/// </summary>
/// <remarks>
/// Count — from <c>sys.partitions</c> (approximate, without scan or locks), 10 min cache
/// per connection string. Config: <c>Health:RawDataPointWarnRows</c>.
/// </remarks>
public static class RawDataPointHealth
{
    /// <summary>Configuration key of the threshold.</summary>
    public const string ThresholdConfigKey = "Health:RawDataPointWarnRows";

    /// <summary>Default R2 review threshold.</summary>
    public const long DefaultThreshold = 20_000_000;

    /// <summary>Key "approaching" (from 80% of the threshold).</summary>
    public const string ApproachingKey = "health.collection.rawPointsApproaching";

    /// <summary>Key "threshold exceeded" (from the threshold inclusive).</summary>
    public const string OverThresholdKey = "health.collection.rawPointsOverThreshold";

    /// <summary>How long the cached value lives.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, (long Rows, DateTime At)> Cache = new(StringComparer.Ordinal);

    /// <summary>Pure status function: Healthy below 80% of the threshold, otherwise Degraded with a key.</summary>
    public static (HealthStatus Status, string? MessageKey) Evaluate(long rows, long threshold)
    {
        if (threshold <= 0)
        {
            return (HealthStatus.Healthy, null);
        }

        if (rows >= threshold)
        {
            return (HealthStatus.Degraded, OverThresholdKey);
        }

        return rows * 5 >= threshold * 4
            ? (HealthStatus.Degraded, ApproachingKey)
            : (HealthStatus.Healthy, null);
    }

    /// <summary>Text parameters: <c>{rows}</c>, <c>{threshold}</c>.</summary>
    public static Dictionary<string, string> Parameters(long rows, long threshold) => new(2)
    {
        ["rows"] = rows.ToString("N0", CultureInfo.InvariantCulture),
        ["threshold"] = threshold.ToString("N0", CultureInfo.InvariantCulture),
    };

    /// <summary>Approximate row count (≥ 0); cached for <see cref="CacheTtl"/>.</summary>
    public static async Task<long> ApproximateRowsAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, DateTime utcNow, CancellationToken ct)
    {
        var cacheKey = db.Database.GetConnectionString() ?? string.Empty;
        if (Cache.TryGetValue(cacheKey, out var hit) && utcNow - hit.At < CacheTtl && utcNow >= hit.At)
        {
            return hit.Rows;
        }

        var rows = await db.Database
            .SqlQueryRaw<long>(
                """
                SELECT CAST(COALESCE(SUM(p.rows), 0) AS bigint) AS Value
                FROM sys.partitions p
                WHERE p.object_id = OBJECT_ID(N'ext.RawDataPoint') AND p.index_id IN (0, 1)
                """)
            .ToListAsync(ct).ConfigureAwait(false);

        var value = rows.Count > 0 ? Math.Max(0, rows[0]) : 0;
        Cache[cacheKey] = (value, utcNow);
        return value;
    }
}
