using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Implementation of <see cref="IRegistryEntryCache"/> over <see cref="IMemoryCache"/>.
/// </summary>
/// <remarks>
/// The key already carries the registry's <c>DataRevision</c> and the resolving date, so there is no explicit
/// invalidation — just as with template version metadata (D-16).
/// An entry change raises the revision, and the next request simply goes for a different
/// key; the old one lives out its life and disappears.
/// </remarks>
public sealed class RegistryEntryCache(IMemoryCache memory) : IRegistryEntryCache
{
    /// <summary>
    /// Entry lifetime ceiling.
    /// </summary>
    /// <remarks>
    /// Needed not for freshness — the revision in the key holds that — but for
    /// memory: without a ceiling each resolving date would leave its own
    /// list in the process forever, and there are 365 dates a year for each registry.
    /// </remarks>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// One flight per key (`RD-05`).
    /// </summary>
    /// <remarks>
    /// The cache is a <c>Singleton</c>, so the dictionary is shared per process. A registry of
    /// 50,000 entries (`RD-06`) is read in one query, but a large one: N
    /// simultaneous misses on one key meant N such reads.
    /// </remarks>
    private readonly SingleFlight<IReadOnlyList<RegistryEntry>> _flight = new();

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryEntry>> GetOrAddAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<RegistryEntry>>> factory,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (memory.TryGetValue(key, out IReadOnlyList<RegistryEntry>? cached) && cached is not null)
        {
            return cached;
        }

        return await _flight.RunAsync(key, token => BuildAsync(key, factory, token), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Reads the registry and puts it into the cache — inside a single flight.</summary>
    private async Task<IReadOnlyList<RegistryEntry>> BuildAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<RegistryEntry>>> factory,
        CancellationToken ct)
    {
        if (memory.TryGetValue(key, out IReadOnlyList<RegistryEntry>? ready) && ready is not null)
        {
            return ready;
        }

        var built = await factory(ct).ConfigureAwait(false);

        // ⚠ `Size` was removed together with the comment about "the cache is bounded by
        // count": the store has no limit and will not have one within this step
        // (explanation — next to `AddMemoryCache` in `DependencyInjection.cs`), and
        // a size without a limit restricts nothing. The ceiling is held by the lifetime here.
        memory.Set(key, built, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Lifetime,
        });

        return built;
    }
}
