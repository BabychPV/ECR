using System.Text;
using Ecr.Application.Ports;
using Microsoft.Extensions.Caching.Distributed;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Import diffs in the distributed cache.
/// </summary>
/// <remarks>
/// ⚠ Distributed specifically, not <c>IMemoryCache</c>. Preview and apply are
/// two HTTP requests, and the second may well land on another instance of the
/// application: in process memory the diff would be found only if lucky,
/// and "apply" would break randomly — the worst kind of failure, since it
/// reproduces in one run out of ten.
/// <para>
/// In production the cache lives in SQL Server (<c>Microsoft.Extensions.Caching.SqlServer</c>),
/// i.e. it survives a restart and needs no separate infrastructure.
/// </para>
/// </remarks>
public sealed class ImportPreviewStore(IDistributedCache cache) : IImportPreviewStore
{
    /// <summary>Key prefix — so that diffs do not mix with the rest of the cache.</summary>
    public const string KeyPrefix = "ecr:import-preview:";

    /// <inheritdoc />
    public Task SaveAsync(string token, string payloadJson, TimeSpan lifetime, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);

        // ⛔ Absolute expiration, not sliding. A sliding one would extend from
        // every page view, and a diff built yesterday would remain
        // applicable as long as the tab is kept open.
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime };

        return cache.SetAsync(Key(token), Encoding.UTF8.GetBytes(payloadJson), options, ct);
    }

    /// <inheritdoc />
    public async Task<string?> FindAsync(string token, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var bytes = await cache.GetAsync(Key(token), ct).ConfigureAwait(false);

        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <inheritdoc />
    public Task RemoveAsync(string token, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        return cache.RemoveAsync(Key(token), ct);
    }

    private static string Key(string token) => KeyPrefix + token;
}
