using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Caching;

/// <summary>Implementation of <see cref="IPermitTaskPlacesCache"/>: for five minutes, bounded by the number of places held.</summary>
/// <remarks>
/// People who ask the same question wait for one search (<see cref="SingleFlight{T}"/>). Different questions, of people with other projects, are searched for
/// one after another: the number on a button may be late, the database is needed by everybody.
/// </remarks>
/// <param name="time">Clock of the lifetime.</param>
/// <param name="maxPlaces">Places held at most by all answers together.</param>
public sealed class PermitTaskPlacesCache(TimeProvider time, int maxPlaces = PermitTaskPlacesCache.MaxPlaces) : IPermitTaskPlacesCache, IDisposable
{
    /// <summary>Places held at most: some ten answers of the largest kind. A larger single answer is not kept.</summary>
    public const int MaxPlaces = 200_000;

    /// <summary>How old an answer gets.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly SingleFlight<PermitTaskPlaces> _flight = new();

    /// <summary>The oldest first: all live equally long.</summary>
    private readonly LinkedList<Held> _held = new();

    private int _places;

    /// <summary>Places held now, an empty answer counted as one.</summary>
    public int PlacesHeld
    {
        get
        {
            lock (_gate)
            {
                return _places;
            }
        }
    }

    /// <inheritdoc />
    public async Task<PermitTaskPlaces> GetOrAddAsync(string key, Func<CancellationToken, Task<PermitTaskPlaces>> search, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(search);
        return Find(key) ?? await _flight.RunAsync(key, token => SearchAsync(key, search, token), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _one.Dispose();

    private async Task<PermitTaskPlaces> SearchAsync(string key, Func<CancellationToken, Task<PermitTaskPlaces>> search, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Find(key) is { } ready)
            {
                return ready;
            }

            // The age counts from the start: what changed during the search may be missing in it.
            var until = time.GetUtcNow() + Lifetime;
            var found = await search(ct).ConfigureAwait(false);
            Keep(new Held(key, found, until, Math.Max(1, found.Places.Count + found.Unfinished.Count)));
            return found;
        }
        finally
        {
            _one.Release();
        }
    }

    private PermitTaskPlaces? Find(string key)
    {
        lock (_gate)
        {
            DropOld();
            return _held.FirstOrDefault(h => string.Equals(h.Key, key, StringComparison.Ordinal))?.Found;
        }
    }

    private void Keep(Held held)
    {
        lock (_gate)
        {
            if (held.Size > maxPlaces)
            {
                return;
            }

            _held.AddLast(held);
            _places += held.Size;
            DropOld();
            while (_places > maxPlaces)
            {
                DropFirst();
            }
        }
    }

    private void DropOld()
    {
        var now = time.GetUtcNow();
        while (_held.First is { } first && first.Value.Until <= now)
        {
            DropFirst();
        }
    }

    private void DropFirst()
    {
        _places -= _held.First!.Value.Size;
        _held.RemoveFirst();
    }

    private sealed record Held(string Key, PermitTaskPlaces Found, DateTimeOffset Until, int Size);
}
