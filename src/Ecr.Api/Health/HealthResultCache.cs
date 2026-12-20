using System.Collections.Concurrent;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Short TTL cache of heavy health-check results: anonymous <c>/health/ready</c>
/// must not hit the storage on every probe. Any status is cached, but no longer than
/// <see cref="Ttl"/> — a changed state is visible within ≤ 10 s.
/// </summary>
public sealed class HealthResultCache(TimeProvider? time = null, TimeSpan? ttl = null)
{
    /// <summary>Default TTL.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, HealthCheckResult Value)> _entries = new();

    /// <summary>Computations already in progress — for single-flight (P1-03).</summary>
    private readonly ConcurrentDictionary<string, Lazy<Task<HealthCheckResult>>> _inflight = new();

    /// <summary>
    /// Ceiling on the number of entries (L1-02): keys are normalized, so there are as many of them
    /// as languages in the registry multiplied by the cached checks (P1-03: jobs, sources,
    /// db, worker); the ceiling is a second line of defence against a new key coming from
    /// request data.
    /// </summary>
    public const int MaxEntries = 32;

    /// <summary>How long an entry lives.</summary>
    public TimeSpan Ttl { get; } = ttl ?? DefaultTtl;

    /// <summary>Number of entries (for ceiling tests).</summary>
    public int Count => _entries.Count;

    /// <summary>Returns a fresh entry or computes and stores a new one.</summary>
    /// <remarks>
    /// ⛔ P1-03 (AUDIT-2026-10-09b): single-flight. Without it, after the TTL expired every
    /// concurrent <c>/health/ready</c> probe computed the check itself (stampede): a hundred
    /// anonymous probes meant a hundred runs of heavy queries and a hundred pool connections. Now
    /// concurrent misses on one key wait for ONE computation.
    ///
    /// ⚠ The computation is run by the first ("leading") call, on ITS token and in its own
    /// DI scope: <c>compute</c> closes over the scoped services (DbContext) of whoever came
    /// first. The leader waits for its computation without <c>WaitAsync</c>, so its scope lives
    /// until the computation ends. The rest wait with <c>WaitAsync(ct)</c> — cancelling a probe
    /// does not affect someone else's computation. If the leader was cancelled (its request was aborted)
    /// or its scope is already released, the rest do not receive someone else's cancellation but
    /// compute on their own. A genuine failure (database unavailable) is shared with everyone rather than
    /// multiplied by retries.
    /// </remarks>
    public async Task<HealthCheckResult> GetOrAddAsync(string key, Func<CancellationToken, Task<HealthCheckResult>> compute, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(compute);

        var now = _time.GetUtcNow();
        if (_entries.TryGetValue(key, out var hit) && now - hit.At < Ttl)
        {
            return hit.Value;
        }

        var mine = new Lazy<Task<HealthCheckResult>>(
            () => compute(ct), LazyThreadSafetyMode.ExecutionAndPublication);
        var shared = _inflight.GetOrAdd(key, mine);
        var leader = ReferenceEquals(shared, mine);

        try
        {
            if (leader)
            {
                var result = await shared.Value.ConfigureAwait(false);

                // ⚠ The write happens BEFORE removal from `_inflight`: otherwise a probe that arrived in between
                // would find neither an entry nor a computation and would compute a second time.
                //
                // ⛔ R2-06: the stamp is the moment the computation FINISHED, not its start (`now` above). A long check
                // (the database responds slowly) with the start stamp would go stale before being written: a result that
                // took longer than the TTL to compute would live "minus the time spent computing" and every next probe would compute again —
                // exactly the storm the cache and single-flight were meant to remove.
                Store(key, _time.GetUtcNow(), result);
                return result;
            }

            try
            {
                return await shared.Value.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The leader was cancelled, not this probe: we compute on our own, in our own scope.
                return await compute(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (!ct.IsCancellationRequested)
            {
                // The leader's scope was released mid-computation: same — we compute on our own.
                return await compute(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (leader)
            {
                _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<HealthCheckResult>>>(key, mine));
            }
        }
    }

    private void Store(string key, DateTimeOffset now, HealthCheckResult result)
    {
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(key))
        {
            foreach (var stale in _entries.Where(e => now - e.Value.At >= Ttl).Select(e => e.Key).ToList())
            {
                _entries.TryRemove(stale, out _);
            }

            if (_entries.Count >= MaxEntries)
            {
                _entries.Clear();
            }
        }

        _entries[key] = (now, result);
    }
}
