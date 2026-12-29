using System.Runtime.ExceptionServices;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Caching;

/// <summary>Implementation of <see cref="IPermitTaskPlacesCache"/>: for five minutes, bounded by the memory of what is held.</summary>
/// <remarks>
/// People who ask the same question wait for one search (<see cref="SingleFlight{T}"/>), and there is one search at a time: the number on a button may be
/// late, the database is needed by everybody. A long search is also followed by a long rest, <see cref="RestAfter"/> times as long as it took, so no question
/// takes more than five percent of one processor; one that failed after a long time is not tried again for five minutes: who asks gets the same failure.
/// </remarks>
/// <param name="time">Clock of the lifetime.</param>
/// <param name="maxBytes">Memory of all answers together, about; the shared one is always kept, the others make room for it.</param>
public sealed class PermitTaskPlacesCache(TimeProvider time, long maxBytes = PermitTaskPlacesCache.MaxBytes) : IPermitTaskPlacesCache, IDisposable
{
    /// <summary>Memory held at most, about.</summary>
    public const long MaxBytes = 20_000_000;

    /// <summary>From this number of different questions within <see cref="Lifetime"/> one search over all projects is cheaper: it costs as much as some five looks.</summary>
    public const int SetsForShared = 5;

    /// <summary>The rest after a search, in times of its length.</summary>
    private const int RestAfter = 20;

    /// <summary>How old an answer gets.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long an answer still serves when a permit has changed since.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <summary>A failure after this time is no accident of the moment: the next search would take as long.</summary>
    private static readonly TimeSpan LongSearch = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly SingleFlight<PermitTaskLook?> _looks = new();
    private readonly SingleFlight<PermitTaskIndex> _searches = new();

    /// <summary>The looks, in the order they were found.</summary>
    private readonly LinkedList<Held<PermitTaskLook>> _held = new();

    /// <summary>The questions asked last, the latest first; <see cref="SetsForShared"/> of them are enough to know.</summary>
    private readonly LinkedList<(string Question, DateTimeOffset At)> _asked = new();

    private Held<PermitTaskIndex>? _shared;

    private (ExceptionDispatchInfo Error, DateTimeOffset Until)? _failed;

    private long _bytes;

    /// <summary>Memory held now, about.</summary>
    public long BytesHeld
    {
        get
        {
            lock (_gate)
            {
                return _bytes + (_shared?.Size ?? 0);
            }
        }
    }

    /// <inheritdoc />
    public async Task<PermitTaskLook?> GetOwnAsync(
        string question, string state, Func<CancellationToken, Task<PermitTaskLook>> look, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(look);
        lock (_gate)
        {
            NoteAsked(question);
            if (FindOwn(question, state) is { } kept)
            {
                return kept;
            }

            if (IsSharedBetter(state))
            {
                return null;
            }
        }

        return await _looks.RunAsync(question, SearchOwnAsync, ct).ConfigureAwait(false);

        Task<PermitTaskLook?> SearchOwnAsync(CancellationToken token) => OneAtATimeAsync<PermitTaskLook?>(
            () => (FindOwn(question, state), IsSharedBetter(state)) switch
            {
                ({ } kept, _) => (true, kept),
                (_, true) => (true, null),
                _ => (false, null),
            },
            async () => await look(token).ConfigureAwait(false),
            (found, startedAt, took) => Keep(new(question, state, found!, startedAt, took, startedAt + LifeAfter(took), SizeOf(question, state, found!))));
    }

    /// <inheritdoc />
    public async Task<PermitTaskIndex> GetSharedAsync(
        DateOnly day, string state, Func<CancellationToken, Task<PermitTaskIndex>> search, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(search);
        var question = day.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        PermitTaskIndex? Find() => FindShared(state) is { } kept && kept.Question == question ? kept.Found : null;
        lock (_gate)
        {
            if (Find() is { } kept)
            {
                return kept;
            }
        }

        return await _searches.RunAsync(question, SearchSharedAsync, ct).ConfigureAwait(false);

        Task<PermitTaskIndex> SearchSharedAsync(CancellationToken token) => OneAtATimeAsync(
            () => Find() is { } kept ? (true, kept) : (false, null!),
            () => search(token),
            (found, startedAt, took) =>
            {
                _shared = new(question, state, found, startedAt, took, startedAt + LifeAfter(took), SizeOf(question, state, found));
                MakeRoom();
            });
    }

    /// <inheritdoc />
    public void Replace(string question, string state, PermitTaskLook found, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(found);
        lock (_gate)
        {
            Keep(new(question, state, found, startedAt, TimeSpan.Zero, startedAt + Lifetime, SizeOf(question, state, found)));
        }
    }

    /// <inheritdoc />
    public void Forget(PermitTaskIndex found)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_shared?.Found, found))
            {
                _shared = null;
            }

            DropWhere(h => ReferenceEquals(h.Found.Index, found));
        }
    }

    /// <inheritdoc />
    public void Dispose() => _one.Dispose();

    /// <summary>How long an answer lives, or a long failure is remembered: five minutes, longer after a search that took long.</summary>
    private static TimeSpan LifeAfter(TimeSpan took) => took * RestAfter > Lifetime ? took * RestAfter : Lifetime;

    private static long SizeOf(string question, string state, PermitTaskLook look)
        => SizeOf(question, state, look.Index) + ((look.Unfinished.Count + look.Order.Count) * (long)sizeof(long));

    /// <summary>A permit is an object with a number and a list; a kind is a value; a place is one number.</summary>
    private static long SizeOf(string question, string state, PermitTaskIndex index)
        => ((question.Length + state.Length) * (long)sizeof(char))
           + index.Permits.Sum(p => 120L + (p.Number.Length * sizeof(char)) + (p.Places.Count * (long)sizeof(int)))
           + (index.Kinds.Count * 32L);

    /// <summary>Waits for its turn, looks again whether somebody has the answer by now, and only then searches.</summary>
    private async Task<T> OneAtATimeAsync<T>(Func<(bool Ready, T Found)> find, Func<Task<T>> search, Action<T, DateTimeOffset, TimeSpan> keep)
    {
        await _one.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (find() is (true, var ready))
                {
                    return ready;
                }

                if (_failed is { } failed)
                {
                    if (failed.Until > time.GetUtcNow())
                    {
                        failed.Error.Throw();
                    }

                    _failed = null;
                }
            }

            // The age counts from the start: what changed during the search may be missing in it.
            var startedAt = time.GetUtcNow();
            try
            {
                var found = await search().ConfigureAwait(false);
                lock (_gate)
                {
                    keep(found, startedAt, time.GetUtcNow() - startedAt);
                }

                return found;
            }
            catch (Exception error) when (time.GetUtcNow() - startedAt >= LongSearch)
            {
                lock (_gate)
                {
                    _failed = (ExceptionDispatchInfo.Capture(error), time.GetUtcNow() + Lifetime);
                }

                throw;
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private void NoteAsked(string question)
    {
        for (var node = _asked.First; node is not null; node = node.Next)
        {
            if (string.Equals(node.Value.Question, question, StringComparison.Ordinal))
            {
                _asked.Remove(node);
                break;
            }
        }

        _asked.AddFirst((question, time.GetUtcNow()));
        if (_asked.Count > SetsForShared)
        {
            _asked.RemoveLast();
        }
    }

    private bool IsSharedBetter(string state)
        => FindShared(state) is not null || (_asked.Count == SetsForShared && _asked.Last!.Value.At > time.GetUtcNow() - Lifetime);

    private PermitTaskLook? FindOwn(string question, string state)
    {
        var now = time.GetUtcNow();
        for (var node = _held.First; node is not null; node = node.Next)
        {
            if (string.Equals(node.Value.Question, question, StringComparison.Ordinal))
            {
                node.Value = Serving(node.Value, state, now);
            }
        }

        DropWhere(h => h.Until <= now);
        return _held.FirstOrDefault(h => string.Equals(h.Question, question, StringComparison.Ordinal))?.Found;
    }

    private Held<PermitTaskIndex>? FindShared(string state)
    {
        var now = time.GetUtcNow();
        if (_shared is { } held)
        {
            held = Serving(held, state, now);
            _shared = held.Until > now ? held : null;
        }

        return _shared;
    }

    /// <summary>A permit has changed: one more minute, or the rest its search needs. The first who notices it sets the end; it only comes nearer.</summary>
    private static Held<T> Serving<T>(Held<T> held, string state, DateTimeOffset now)
    {
        if (string.Equals(held.State, state, StringComparison.Ordinal))
        {
            return held;
        }

        var last = now + (held.Took * RestAfter > Grace ? held.Took * RestAfter : Grace);
        return last < held.Until ? held with { Until = last } : held;
    }

    private void Keep(Held<PermitTaskLook> held)
    {
        // A search that began before somebody looked anew is right for its own request only.
        if (_held.Any(h => string.Equals(h.Question, held.Question, StringComparison.Ordinal) && h.StartedAt > held.StartedAt))
        {
            return;
        }

        DropWhere(h => string.Equals(h.Question, held.Question, StringComparison.Ordinal));
        if (held.Size > maxBytes)
        {
            return;
        }

        _held.AddLast(held);
        _bytes += held.Size;
        var now = time.GetUtcNow();
        DropWhere(h => h.Until <= now);
        MakeRoom();
    }

    private void MakeRoom()
    {
        while (_held.First is { } oldest && _bytes + (_shared?.Size ?? 0) > maxBytes)
        {
            Drop(oldest);
        }
    }

    private void DropWhere(Predicate<Held<PermitTaskLook>> isGone)
    {
        for (var node = _held.First; node is not null;)
        {
            var next = node.Next;
            if (isGone(node.Value))
            {
                Drop(node);
            }

            node = next;
        }
    }

    private void Drop(LinkedListNode<Held<PermitTaskLook>> node)
    {
        _bytes -= node.Value.Size;
        _held.Remove(node);
    }

    private sealed record Held<T>(string Question, string State, T Found, DateTimeOffset StartedAt, TimeSpan Took, DateTimeOffset Until, long Size);
}
