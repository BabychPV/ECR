using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Implementation of <see cref="IRegistryEntryCache"/>: resolved entry lists, bounded by the number of rows held.
/// </summary>
/// <remarks>
/// <para>
/// The key carries the data revision and the resolving date, so a change of a registry needs no invalidation: the next request
/// asks for another key. ⛔ But the old list used to live on for fifteen minutes, one more copy per revision and date and no
/// ceiling: a synchronisation raising the revision of a large registry again and again held all of them in memory at once.
/// </para>
/// <para>
/// Now a list of a later revision drops the lists of the earlier ones at once, and above <c>maxRows</c> the lists not asked for
/// the longest go first. ⚠ Own storage, not the shared <c>IMemoryCache</c>: a limit there would need a size from every writer
/// of the process, the sign-in path among them (see <c>AddMemoryCache</c> in <c>DependencyInjection.cs</c>).
/// </para>
/// </remarks>
/// <param name="time">Clock of the lifetime.</param>
/// <param name="maxRows">Ceiling of the rows held by all lists together.</param>
public sealed class RegistryEntryCache(TimeProvider time, long maxRows = RegistryEntryCache.MaxRows) : IRegistryEntryCache
{
    /// <summary>
    /// Rows held at most: eight states of a registry of 25,000 entries, the largest there is, or some hundred usual ones.
    /// </summary>
    public const long MaxRows = 200_000;

    /// <summary>A list nobody replaces is given up after this time.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly Lock _gate = new();
    private readonly Dictionary<RegistryEntryListKey, LinkedListNode<Held>> _lists = [];

    /// <summary>In the order of use: the last asked for at the end.</summary>
    private readonly LinkedList<Held> _byUse = new();

    /// <summary>
    /// One flight per key (`RD-05`).
    /// </summary>
    /// <remarks>
    /// The cache is a <c>Singleton</c>, so the dictionary is shared per process. A registry of
    /// 50,000 entries (`RD-06`) is read in one query, but a large one: N
    /// simultaneous misses on one key meant N such reads.
    /// </remarks>
    private readonly SingleFlight<IReadOnlyList<RegistryEntry>> _flight = new();

    private long _rows;

    /// <summary>Rows held now.</summary>
    public long RowsHeld
    {
        get
        {
            lock (_gate)
            {
                return _rows;
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryEntry>> GetOrAddAsync(
        RegistryEntryListKey key,
        Func<CancellationToken, Task<IReadOnlyList<RegistryEntry>>> factory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (Find(key) is { } cached)
        {
            return cached;
        }

        return await _flight.RunAsync($"{key.Scope}|{key.Revision}|{key.Slice}", token => BuildAsync(key, factory, token), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Reads the registry and puts it into the cache — inside a single flight.</summary>
    private async Task<IReadOnlyList<RegistryEntry>> BuildAsync(
        RegistryEntryListKey key,
        Func<CancellationToken, Task<IReadOnlyList<RegistryEntry>>> factory,
        CancellationToken ct)
    {
        if (Find(key) is { } ready)
        {
            return ready;
        }

        var built = await factory(ct).ConfigureAwait(false);
        Keep(key, built);
        return built;
    }

    private IReadOnlyList<RegistryEntry>? Find(RegistryEntryListKey key)
    {
        lock (_gate)
        {
            if (!_lists.TryGetValue(key, out var node))
            {
                return null;
            }

            if (node.Value.Until <= time.GetUtcNow())
            {
                Drop(node);
                return null;
            }

            _byUse.Remove(node);
            _byUse.AddLast(node);
            return node.Value.List;
        }
    }

    private void Keep(RegistryEntryListKey key, IReadOnlyList<RegistryEntry> list)
    {
        var now = time.GetUtcNow();
        var held = new Held(key, list, now + Lifetime);

        lock (_gate)
        {
            var superseded = false;
            for (var node = _byUse.First; node is not null;)
            {
                var next = node.Next;
                var other = node.Value.Key;
                var same = string.Equals(other.Scope, key.Scope, StringComparison.Ordinal);
                superseded |= same && other.Revision > key.Revision;
                if (node.Value.Until <= now || (same && other.Revision < key.Revision) || other == key)
                {
                    Drop(node);
                }

                node = next;
            }

            // A request that began before the change may finish after it: its list is right for that request only.
            if (superseded || held.Weight > maxRows)
            {
                return;
            }

            while (_rows + held.Weight > maxRows && _byUse.First is { } oldest)
            {
                Drop(oldest);
            }

            _lists[key] = _byUse.AddLast(held);
            _rows += held.Weight;
        }
    }

    private void Drop(LinkedListNode<Held> node)
    {
        _byUse.Remove(node);
        _lists.Remove(node.Value.Key);
        _rows -= node.Value.Weight;
    }

    private sealed record Held(RegistryEntryListKey Key, IReadOnlyList<RegistryEntry> List, DateTimeOffset Until)
    {
        /// <summary>An empty list takes room too: without a weight there would be no ceiling for them.</summary>
        public long Weight => Math.Max(1, List.Count);
    }
}
