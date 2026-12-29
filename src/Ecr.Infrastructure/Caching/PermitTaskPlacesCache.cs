using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Caching;

/// <summary>Implementation of <see cref="IPermitTaskPlacesCache"/>: for five minutes, bounded by the memory of what is held, counted in places.</summary>
/// <remarks>
/// People who ask the same question wait for one search (<see cref="SingleFlight{T}"/>). Different questions, of people with other projects, are searched for
/// one after another: the number on a button may be late, the database is needed by everybody.
/// </remarks>
/// <param name="time">Clock of the lifetime.</param>
/// <param name="maxPlaces">Places held at most by all answers together, their keys included.</param>
public sealed class PermitTaskPlacesCache(TimeProvider time, int maxPlaces = PermitTaskPlacesCache.MaxPlaces) : IPermitTaskPlacesCache, IDisposable
{
    /// <summary>Places held at most: some ten answers of the largest kind. A larger single answer is not kept.</summary>
    public const int MaxPlaces = 200_000;

    /// <summary>
    /// Bytes counted as one place. The key names every project of the reader and, for a later look, every permit asked for: an empty answer for a thousand
    /// projects is some ten thousand bytes, not one place.
    /// </summary>
    private const int BytesOfPlace = 100;

    /// <summary>How old an answer gets.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly SingleFlight<PermitTaskPlaces> _flight = new();

    /// <summary>In the order they were found.</summary>
    private readonly LinkedList<Held> _held = new();

    private int _places;

    /// <summary>Places held now, an empty answer counted as one; long keys and lists of permits count as the places they take the memory of.</summary>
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
    public async Task<PermitTaskPlaces> GetOrAddAsync(
        string question, string step, Func<CancellationToken, Task<PermitTaskPlaces>> search, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentException.ThrowIfNullOrWhiteSpace(step);
        ArgumentNullException.ThrowIfNull(search);
        return Find(question, step)
               ?? await _flight.RunAsync($"{step}|{question}", token => SearchAsync(question, step, search, token), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Replace(string question, string step, PermitTaskPlaces found, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(found);
        var held = NewHeld(question, step, found, startedAt);
        lock (_gate)
        {
            for (var node = _held.First; node is not null;)
            {
                var next = node.Next;
                if (string.Equals(node.Value.Question, question, StringComparison.Ordinal) && node.Value.Until <= held.Until)
                {
                    Drop(node);
                }

                node = next;
            }
        }

        Keep(held);
    }

    /// <inheritdoc />
    public void Dispose() => _one.Dispose();

    private async Task<PermitTaskPlaces> SearchAsync(
        string question, string step, Func<CancellationToken, Task<PermitTaskPlaces>> search, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Find(question, step) is { } ready)
            {
                return ready;
            }

            // The age counts from the start: what changed during the search may be missing in it.
            var startedAt = time.GetUtcNow();
            var found = await search(ct).ConfigureAwait(false);
            Keep(NewHeld(question, step, found, startedAt));
            return found;
        }
        finally
        {
            _one.Release();
        }
    }

    private static Held NewHeld(string question, string step, PermitTaskPlaces found, DateTimeOffset startedAt)
        => new(question, step, found, startedAt + Lifetime, SizeOf(question, step, found));

    private static int SizeOf(string question, string step, PermitTaskPlaces found)
    {
        var bytes = ((question.Length + step.Length) * (long)sizeof(char)) + (found.Order.Count * (long)sizeof(long));
        return (int)Math.Clamp(found.Places.Count + found.Unfinished.Count + (bytes / BytesOfPlace), 1, int.MaxValue);
    }

    private PermitTaskPlaces? Find(string question, string step)
    {
        lock (_gate)
        {
            DropOld();
            return _held.FirstOrDefault(
                h => string.Equals(h.Question, question, StringComparison.Ordinal) && string.Equals(h.Step, step, StringComparison.Ordinal))?.Found;
        }
    }

    private void Keep(Held held)
    {
        lock (_gate)
        {
            // A search that began before somebody looked anew is right for its own request only.
            if (held.Size > maxPlaces
                || _held.Any(h => string.Equals(h.Question, held.Question, StringComparison.Ordinal) && h.Until > held.Until))
            {
                return;
            }

            _held.AddLast(held);
            _places += held.Size;
            DropOld();
            while (_places > maxPlaces)
            {
                Drop(_held.First!);
            }
        }
    }

    private void DropOld()
    {
        var now = time.GetUtcNow();
        for (var node = _held.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Until <= now)
            {
                Drop(node);
            }

            node = next;
        }
    }

    private void Drop(LinkedListNode<Held> node)
    {
        _places -= node.Value.Size;
        _held.Remove(node);
    }

    private sealed record Held(string Question, string Step, PermitTaskPlaces Found, DateTimeOffset Until, int Size);
}
