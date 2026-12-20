using System.Collections.Concurrent;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// One build per key: N simultaneous callers on a cold key get
/// the result of ONE build, rather than launching N of them.
/// </summary>
/// <typeparam name="T">What is built (snapshot, profile, registry list).</typeparam>
/// <remarks>
/// <para>
/// ⛔ The subject of `RD-05`. The classic "<c>TryGetValue</c> → build →
/// <c>Set</c>" triple has NOTHING between the first and third step: on a cold key
/// a hundred simultaneous requests produce a hundred builds, each with its own database queries,
/// and only the last one wins <c>Set</c>. The cache "works" meanwhile — on the second
/// request; the price of the first is exactly the peak that the cache was
/// introduced to smooth out.
/// </para>
/// <para>
/// ⚠ <b>The main trap of the technique is the exception.</b> <see cref="Lazy{T}"/> in
/// <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/> mode caches the factory's
/// EXCEPTION forever, and a dictionary entry left after a failed build
/// would hand that exception to all subsequent callers until the process restarts.
/// That is, one transient database error would turn into a permanent failure for
/// that key. So the entry is removed in <c>finally</c> — and a separate test
/// is aimed precisely at this
/// (<c>Кинута_побудова_не_кешується_наступний_виклик_пробує_знову</c>).
/// </para>
/// <para>
/// ⚠ <b>Cancellation.</b> The shared build runs with
/// <see cref="CancellationToken.None"/> deliberately. The FIRST caller's token here
/// would be a shared fate: one browser's abort would take down the other forty-nine
/// requests, which know nothing about it. Instead the owner (the one whose entry
/// went into the dictionary) waits for the build to finish — that keeps alive its own
/// <c>DbContext</c>, on which the build runs — while the rest wait with their OWN
/// token and are free to leave without breaking anything. The cost: an abandoned build
/// finishes reading its few queries. It is bounded and fills the cache, so the work is not
/// wasted.
/// </para>
/// </remarks>
public sealed class SingleFlight<T>
{
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> _inFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// How many builds are in flight right now.
    /// </summary>
    /// <remarks>
    /// Needed by tests: "the build finished" and "the entry was removed" are different
    /// claims, and it is the second one that breaks unnoticed.
    /// </remarks>
    public int Pending => _inFlight.Count;

    /// <summary>Runs the build exactly once per key.</summary>
    /// <param name="key">Build key — the same one under which the result will be stored.</param>
    /// <param name="build">Build; called at most once per flight.</param>
    /// <param name="ct">THIS caller's token, not a shared one.</param>
    /// <returns>The result of the shared build.</returns>
    public Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> build, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(build);

        // ⚠ The `Lazy` is created BEFORE `GetOrAdd` and with the by-value overload,
        // not the factory one: `ConcurrentDictionary` is allowed to call the factory from
        // several threads at once, and then "who is the owner" would become a question
        // without an answer. Creating a `Lazy` starts nothing — the build
        // starts only on `.Value`.
        var mine = new Lazy<Task<T>>(
            () => BuildAndReleaseAsync(key, build),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var shared = _inFlight.GetOrAdd(key, mine);

        if (ReferenceEquals(shared, mine))
        {
            // The owner waits without its own token: its scope (and with it the DbContext
            // on which the build runs) must live until the build completes.
            return shared.Value;
        }

        return ct.CanBeCanceled ? shared.Value.WaitAsync(ct) : shared.Value;
    }

    /// <summary>A build after which the in-flight entry disappears — whether success or exception.</summary>
    private async Task<T> BuildAndReleaseAsync(string key, Func<CancellationToken, Task<T>> build)
    {
        try
        {
            return await build(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            // ⚠ Removal without an identity check is safe: a new `Lazy` can
            // go under this key only AFTER the previous one has disappeared, and
            // the previous one disappears right here. A caller that managed to take this same
            // entry with an already completed task will get its result —
            // it holds a reference, not the key.
            _inFlight.TryRemove(key, out _);
        }
    }
}
