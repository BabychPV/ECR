using Ecr.Application.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Caching;

/// <summary>Implementation of <see cref="IPermitTaskPlacesCache"/>: for five minutes, bounded by the memory of what is held.</summary>
/// <remarks>
/// People who ask the same question wait for one look (<see cref="SingleFlight{T}"/>), and one step is taken at a time, a look or a part of the shared search:
/// the number on a button may be late, the database is needed by everybody. After a change of a permit a long search is not repeated at once, but after
/// <see cref="RestAfter"/> times its length; no answer gets older than <see cref="Lifetime"/>, however long the search.
/// <para>
/// The shared search runs in the background, part by part, and its answer takes the place of the old one only when it is whole. A reader who finds none
/// waits for <see cref="Patience"/>; then they are told that the number is not known yet. A look waits as long for its turn and no longer. A part that fails is
/// repeated by itself; when that doesn't help either, the next search begins after <see cref="Grace"/>, and until then every reader is looked at alone: one
/// permit that is too big for a part must not take the number from everybody. The same when the places of all projects get larger than their own limit: the
/// search stops, what it has found is dropped, and the next one begins after <see cref="Lifetime"/>.
/// </para>
/// <para>What has ended leaves the memory within <see cref="Lifetime"/>, also when nobody asks any more.</para>
/// </remarks>
/// <param name="time">Clock of the lifetime.</param>
/// <param name="maxBytes">Memory of all answers together, about; the shared one is always kept, the others make room for it, down to a tenth.</param>
/// <param name="maxSharedBytes">
/// Memory for the shared places at most, about (<see cref="MaxSharedMegabytesKey"/>), with all that the search for new ones needs beside the old ones
/// (<see cref="PermitTaskIndex.Builder.BytesAtMost"/>). When it is not enough, none are kept at all.
/// </param>
/// <param name="logger">Hears of searches and their failures: how many parts, never what was found.</param>
public sealed partial class PermitTaskPlacesCache(
    TimeProvider time,
    long maxBytes = PermitTaskPlacesCache.MaxBytes,
    long maxSharedBytes = PermitTaskPlacesCache.DefaultMaxSharedMegabytes * PermitTaskPlacesCache.Megabyte,
    ILogger<PermitTaskPlacesCache>? logger = null) : IPermitTaskPlacesCache, IDisposable
{
    /// <summary>Configuration key of the limit of the shared places, megabytes.</summary>
    public const string MaxSharedMegabytesKey = "Cache:PermitTaskPlacesMaxMegabytes";

    /// <summary>The limit when the configuration does not say, as in appsettings.json.</summary>
    public const int DefaultMaxSharedMegabytes = 100;

    /// <summary>A megabyte in bytes.</summary>
    public const long Megabyte = 1_000_000;

    /// <summary>Memory held at most, about.</summary>
    public const long MaxBytes = 20_000_000;

    /// <summary>
    /// The part of the memory that is always left to the looks of single readers. Without it, shared places that fill the memory would send who has handed over a
    /// document to a new look with every number they ask for.
    /// </summary>
    private const int PartOfLooks = 10;

    /// <summary>From this number of different questions within <see cref="Lifetime"/> one search over all projects is cheaper: it costs as much as some five looks.</summary>
    public const int SetsForShared = 5;

    /// <summary>The rest after a search when a permit has changed since, in times of its length; the end of the answer comes first.</summary>
    private const int RestAfter = 20;

    /// <summary>How old an answer gets.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long an answer still serves when a permit has changed since.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <summary>How often a step of the shared search is tried.</summary>
    public const int Attempts = 3;

    /// <summary>A failure after this time is no accident of the moment: the next look would take as long, and the shared search goes in small parts.</summary>
    private static readonly TimeSpan LongLook = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly SingleFlight<PermitTaskLook?> _looks = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ILogger _log = logger ?? NullLogger<PermitTaskPlacesCache>.Instance;

    /// <summary>The looks, in the order they were found.</summary>
    private readonly LinkedList<Held<PermitTaskLook>> _held = new();

    /// <summary>The questions asked last, the latest first; <see cref="SetsForShared"/> of them are enough to know.</summary>
    private readonly LinkedList<(string Question, DateTimeOffset At)> _asked = new();

    private Held<PermitTaskIndex>? _shared;

    /// <summary>The shared search that runs, or the last one.</summary>
    private Task _search = Task.CompletedTask;

    /// <summary>No shared search before this time: the last one has failed.</summary>
    private DateTimeOffset _restsUntil;

    /// <summary>No look before this time: one has failed after a long time.</summary>
    private DateTimeOffset _looksRestUntil;

    private long _bytes;

    /// <summary>Takes away what has ended while nobody asks.</summary>
    private ITimer? _sweep;

    private bool _isSweepDue;

    /// <summary>How long a reader waits for the shared search, a small one is ready by then, and for the turn of their own look.</summary>
    internal TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The pause before a failed step is repeated.</summary>
    internal TimeSpan RepeatAfter { get; init; } = TimeSpan.FromSeconds(2);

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

        // Waits for its turn, but not behind a slow part; looks again whether somebody has the answer by now, and only then looks.
        async Task<PermitTaskLook?> SearchOwnAsync(CancellationToken token)
        {
            if (!await _one.WaitAsync(Patience, token).ConfigureAwait(false))
            {
                return null;
            }

            try
            {
                lock (_gate)
                {
                    if (FindOwn(question, state) is { } kept)
                    {
                        return kept;
                    }

                    if (IsSharedBetter(state))
                    {
                        return null;
                    }
                }

                // The age counts from the start: what changed during the look may be missing in it.
                var startedAt = time.GetUtcNow();
                try
                {
                    var found = await look(token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        Keep(new(question, state, found, startedAt, time.GetUtcNow() - startedAt, startedAt + Lifetime, SizeOf(question, state, found)));
                    }

                    return found;
                }
                catch (Exception error) when (time.GetUtcNow() - startedAt >= LongLook)
                {
                    LogLookFailed(_log, error);
                    lock (_gate)
                    {
                        _looksRestUntil = time.GetUtcNow() + Lifetime;
                    }

                    return null;
                }
            }
            finally
            {
                _one.Release();
            }
        }
    }

    /// <inheritdoc />
    public async Task<PermitTaskIndex?> GetSharedAsync(
        PermitTaskQuestion question, string state, IPermitTaskSearch search, PermitTaskIndex? outdated, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(search);
        var day = question.Today.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        Held<PermitTaskIndex>? Find() => FindShared(state) is { } kept && kept.Question == day && !ReferenceEquals(kept.Found, outdated) ? kept : null;
        Task running;
        lock (_gate)
        {
            if (Find() is { } kept)
            {
                // The next answer is to be there before this one ends: one and a half times what the last search took.
                if (kept.Until - time.GetUtcNow() <= kept.Took * 1.5)
                {
                    Start();
                }

                return kept.Found;
            }

            Start();
            running = _search;
        }

        // The search itself never fails for who waits.
        await Task.WhenAny(running, Task.Delay(Patience, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Find()?.Found;
        }

        void Start()
        {
            if (!_search.IsCompleted || _restsUntil > time.GetUtcNow() || _stop.IsCancellationRequested)
            {
                return;
            }

            var stop = _stop.Token;
            using var flow = WithoutRequest();
            _search = Task.Run(() => SearchAllAsync(day, question, state, search, stop), CancellationToken.None);
        }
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
            DropWhere(h => ReferenceEquals(h.Found.Index, found));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate)
        {
            _sweep?.Dispose();
            _sweep = null;
        }

        _stop.Dispose();
        _one.Dispose();
    }

    private static long SizeOf(string question, string state, PermitTaskLook look)
        => SizeOf(question, state, look.Index) + ((look.Unfinished.Count + look.Order.Count) * (long)sizeof(long));

    private static long SizeOf(string question, string state, PermitTaskIndex index) => ((question.Length + state.Length) * (long)sizeof(char)) + index.Bytes;

    /// <summary>Nothing of the request that happens to start it goes along: neither its user nor its trace.</summary>
    private static AsyncFlowControl? WithoutRequest() => ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();

    /// <summary>The whole search, part by part. Between two parts a look of a reader may take its turn.</summary>
    private async Task SearchAllAsync(string day, PermitTaskQuestion question, string state, IPermitTaskSearch search, CancellationToken stop)
    {
        // The age counts from the start: what changed during the search may be missing in it.
        var startedAt = time.GetUtcNow();
        try
        {
            var parts = await StepAsync(() => search.SplitAsync(question, stop), stop).ConfigureAwait(false);
            var index = new PermitTaskIndex.Builder();
            foreach (var part in parts)
            {
                index.AddPart(await StepAsync(() => search.SearchAsync(question, part, stop), stop).ConfigureAwait(false));
                if (index.BytesAtMost > maxSharedBytes)
                {
                    LogTooLarge(_log, maxSharedBytes / Megabyte, MaxSharedMegabytesKey);
                    lock (_gate)
                    {
                        _restsUntil = time.GetUtcNow() + Lifetime;
                    }

                    return;
                }
            }

            var found = index.Build();
            var took = time.GetUtcNow() - startedAt;
            lock (_gate)
            {
                _shared = new(day, state, found, startedAt, took, startedAt + Lifetime, SizeOf(day, state, found));
                MakeRoom();
                SweepLater();
            }

            LogSearched(_log, parts.Count, (long)took.TotalMilliseconds);
        }
#pragma warning disable CA1031 // Nobody waits for this task: the failure goes to the log, the readers are told that the number is not known.
        catch (Exception error)
#pragma warning restore CA1031
        {
            if (stop.IsCancellationRequested)
            {
                return;
            }

            LogSearchFailed(_log, error);
            lock (_gate)
            {
                _restsUntil = time.GetUtcNow() + Grace;
            }
        }
    }

    /// <summary>One step of the search in its turn, and once more by itself when it fails.</summary>
    private async Task<T> StepAsync<T>(Func<Task<T>> step, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await InTurnAsync(step, stop).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < Attempts && !stop.IsCancellationRequested)
            {
                LogStepFailed(_log, error, attempt);
            }

            await Task.Delay(RepeatAfter, stop).ConfigureAwait(false);
        }
    }

    private async Task<T> InTurnAsync<T>(Func<Task<T>> step, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await step().ConfigureAwait(false);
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

    /// <summary>The shared places are kept already, looks take too long, or many sets ask; the last only while there is a shared search to wait for.</summary>
    private bool IsSharedBetter(string state)
    {
        var now = time.GetUtcNow();
        return FindShared(state) is not null
               || _looksRestUntil > now
               || (_restsUntil <= now && _asked.Count == SetsForShared && _asked.Last!.Value.At > now - Lifetime);
    }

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
        if (held.Size > RoomOfLooks)
        {
            return;
        }

        _held.AddLast(held);
        _bytes += held.Size;
        var now = time.GetUtcNow();
        DropWhere(h => h.Until <= now);
        MakeRoom();
        SweepLater();
    }

    /// <summary>One timer for all that is kept, only while something is.</summary>
    private void SweepLater()
    {
        if (_isSweepDue || _stop.IsCancellationRequested)
        {
            return;
        }

        _isSweepDue = true;
        using var flow = WithoutRequest();
        _sweep?.Dispose();
        _sweep = time.CreateTimer(static cache => ((PermitTaskPlacesCache)cache!).Sweep(), this, Lifetime, Timeout.InfiniteTimeSpan);
    }

    private void Sweep()
    {
        lock (_gate)
        {
            _isSweepDue = false;
            var now = time.GetUtcNow();
            DropWhere(h => h.Until <= now);
            if (_shared is { } shared && shared.Until <= now)
            {
                _shared = null;
            }

            if (_shared is not null || _held.Count > 0)
            {
                SweepLater();
            }
        }
    }

    /// <summary>Memory for the looks: what the shared places leave, but never less than their part.</summary>
    private long RoomOfLooks => Math.Max(maxBytes - (_shared?.Size ?? 0), maxBytes / PartOfLooks);

    private void MakeRoom()
    {
        while (_held.First is { } oldest && _bytes > RoomOfLooks)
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Permits of all projects for the number of tasks: {Parts} parts, {ElapsedMs} ms.")]
    private static partial void LogSearched(ILogger logger, int parts, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Permits of all projects for the number of tasks: a part failed, attempt {Attempt}.")]
    private static partial void LogStepFailed(ILogger logger, Exception error, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Permits of all projects for the number of tasks: the search failed. If a part times out each time: one permit with more than about 600,000 cells in open months does not fit into a part.")]
    private static partial void LogSearchFailed(ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Permits of all projects for the number of tasks: the search needs more than {MaxMegabytes} MB, nothing is kept. For five minutes each reader is looked at alone. The limit is {Key}.")]
    private static partial void LogTooLarge(ILogger logger, long maxMegabytes, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Permits of one reader for the number of tasks: the look failed after a long time.")]
    private static partial void LogLookFailed(ILogger logger, Exception error);
}
