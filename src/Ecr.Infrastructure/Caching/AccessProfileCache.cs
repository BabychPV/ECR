using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Access profile cache. The profile is built **once per session**: resolving permissions
/// per cell is guaranteed to kill performance, because the table-open budget
/// gives permissions 50 ms for the whole request (FR-6.10).
/// </summary>
public sealed class AccessProfileCache(IMemoryCache memory, CacheLifetimes? lifetimes = null) : IAccessProfileInvalidator, IDisposable
{
    /// <inheritdoc />
    public void Dispose()
    {
        _all.Dispose();
        foreach (var source in _userTokens.Values)
        {
            source.Dispose();
        }
    }

    /// <summary>Per-user write tokens: cancellation removes ALL of the user's entries regardless of the group fingerprint.</summary>
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _userTokens = new();

    /// <summary>"All" token: cancellation resets the entire profile cache.</summary>
    private CancellationTokenSource _all = new();

    /// <summary>Reset counter: a profile built DURING a reset is not put into the cache stale.</summary>
    private long _epoch;

    /// <summary>
    /// One flight per key (`RD-05`).
    /// </summary>
    /// <remarks>
    /// ⚠ A field, not a parameter: the cache itself is a <c>Singleton</c> (see
    /// <c>DependencyInjection</c>), so the dictionary is shared per process anyway.
    ///
    /// ⛔ Why sharing the profile BUILD is safe. The key consists of
    /// (user, stamp, group fingerprint), and the factory of the only caller —
    /// <c>AccessDecisionService.BuildProfileAsync</c> — builds the profile from exactly
    /// these same three values. So two simultaneous misses on one key
    /// build IDENTICAL profiles, and giving them a shared result is not the same
    /// as mixing up profiles (`Q-187`). A simulation profile never comes here
    /// at all: <c>SimulationService</c> builds it outside the cache and with a different
    /// <c>CacheKey</c>; the check below remains a second line of defence.
    /// </remarks>
    private readonly SingleFlight<Built> _flight = new();

    /// <summary>
    /// Entry lifetime ceiling.
    /// </summary>
    /// <remarks>
    /// Invalidation is not needed here — <c>SecurityStamp</c> in the key does it —
    /// but without a ceiling a disabled user's entry would live in memory until
    /// the process restarts. This is not about access (the stamp changes), but about memory.
    ///
    /// ⚠ 60 min is a DEFAULT (<see cref="CacheLifetimes.DefaultAccessProfileMinutes"/>),
    /// not a constant: the value is taken from <c>Cache:AccessProfileSlidingMinutes</c>
    /// (`S-13`; <c>appsettings.json</c> is 60 too). The former "30 min" in comments is outdated.
    /// </remarks>
    private TimeSpan Lifetime => (lifetimes ?? CacheLifetimes.Default).AccessProfile;

    /// <summary>Returns the profile from the cache or builds it.</summary>
    /// <param name="userId">User.</param>
    /// <param name="securityStamp">Security stamp — part of the key.</param>
    /// <param name="groupsFingerprint">
    /// Fingerprint of the groups the profile will be built with on a miss
    /// (<see cref="Key"/>) — a REQUIRED parameter, not one with a default
    /// (`Q-187`): it was a forgotten third argument here that allowed the profile of
    /// the user's own session (with groups) and the admin-view / simulation profile
    /// (without groups) of the same user to land in ONE `IMemoryCache` entry, even though
    /// `AccessProfile.CacheKey` already computed this fingerprint
    /// — just not as the real lookup key.
    /// </param>
    /// <param name="factory">Profile construction on a miss.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AccessProfile> GetOrCreateAsync(
        int userId, string securityStamp, string groupsFingerprint,
        Func<CancellationToken, Task<AccessProfile>> factory, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(securityStamp);
        ArgumentNullException.ThrowIfNull(groupsFingerprint);
        ArgumentNullException.ThrowIfNull(factory);

        // A change of roles or password changes SecurityStamp, so the old entry simply
        // stops being used — explicit invalidation is not needed.
        var key = Key(userId, securityStamp, groupsFingerprint);

        // ⛔ fail-closed: if the reset failed, the cache may have kept stale profiles, so
        // we neither read them nor store new ones until InvalidateAll succeeds.
        if (IsDirty)
        {
            Observability.InfrastructureMetrics.RecordCache(Observability.InfrastructureMetrics.AccessProfileCacheName, hit: false);
            return await factory(ct).ConfigureAwait(false);
        }

        if (memory.TryGetValue(key, out AccessProfile? cached) && cached is not null)
        {
            Observability.InfrastructureMetrics.RecordCache(Observability.InfrastructureMetrics.AccessProfileCacheName, hit: true);
            return cached;
        }

        Observability.InfrastructureMetrics.RecordCache(Observability.InfrastructureMetrics.AccessProfileCacheName, hit: false);

        // ⛔ A hundred people signing in at 9:00 is a hundred misses on DIFFERENT
        // keys, but one person with ten tabs produces ten misses on ONE key, and each
        // built the profile separately (`RD-05`).
        //
        // ⚠ Someone who joined an already running flight could get a profile
        // built BEFORE the reset (before the grant commit). So the profile carries the epoch
        // under which it was built; if a reset happened — one rebuild (the second attempt is the last).
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var built = await _flight.RunAsync(key, token => BuildAsync(userId, key, factory, token), ct)
                .ConfigureAwait(false);
            if (built.Epoch == Interlocked.Read(ref _epoch))
            {
                return built.Profile;
            }
        }

        // ⛔ ent7 P3-5: a reset happened during the second flight as well — the joiner could get a profile
        // without the new deny. We build outside the flight (not stored in the cache) rather than returning the "last" flight.
        return await factory(ct).ConfigureAwait(false);
    }

    /// <summary>A profile together with the reset epoch under which it was built.</summary>
    private readonly record struct Built(AccessProfile Profile, long Epoch);

    /// <summary>Builds the profile and puts it into the cache — inside a single flight.</summary>
    private async Task<Built> BuildAsync(
        int userId, string key, Func<CancellationToken, Task<AccessProfile>> factory, CancellationToken ct)
    {
        if (memory.TryGetValue(key, out AccessProfile? ready) && ready is not null)
        {
            return new Built(ready, Interlocked.Read(ref _epoch));
        }

        var epoch = Interlocked.Read(ref _epoch);
        var all = _all;
        var userToken = _userTokens.GetOrAdd(userId, _ => new CancellationTokenSource());
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var profile = await factory(ct).ConfigureAwait(false);
        Observability.InfrastructureMetrics.RecordAccessProfileBuild(
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);

        // ⛔ A simulation profile NEVER gets into the cache (FR-6.16a item 4).
        // The key consists of user and stamp — so the subject's profile would sit
        // under a key by which the real user would get someone else's permissions together
        // with the IsSimulation flag. Simulation is rare, rebuilding is cheap.
        // A reset that happened while the profile was being built makes it possibly stale: we return it but do not cache it.
        if (!profile.IsSimulation && Interlocked.Read(ref _epoch) == epoch && !IsDirty)
        {
            var options = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime };
            options.AddExpirationToken(new CancellationChangeToken(all.Token));
            options.AddExpirationToken(new CancellationChangeToken(userToken.Token));
            memory.Set(key, profile, options);
        }

        return new Built(profile, epoch);
    }

    /// <inheritdoc />
    public void MarkInvalidationFailed()
    {
        Interlocked.Increment(ref _failGen);
        Observability.InfrastructureMetrics.RecordAccessProfileInvalidationFailure();
    }

    /// <summary>Reset failure counter; the cache is "dirty" until <see cref="_cleanGen"/> catches up.</summary>
    private long _failGen;

    /// <summary>The largest <see cref="_failGen"/> read at the START of a successful <see cref="InvalidateAll"/>.</summary>
    private long _cleanGen;

    /// <summary>Reset failed: the cache is neither read nor filled until a successful <see cref="InvalidateAll"/>.</summary>
    private bool IsDirty => Volatile.Read(ref _failGen) != Volatile.Read(ref _cleanGen);

    /// <inheritdoc />
    public void InvalidateUser(int userId)
    {
        Interlocked.Increment(ref _epoch);
        if (_userTokens.TryRemove(userId, out var source))
        {
            source.Cancel(); // not Dispose: a parallel build may still take source.Token
        }
    }

    /// <inheritdoc />
    public void InvalidateAll()
    {
        // A failure registered AFTER this reset started is not cleared by it: we clear only
        // failures that happened before the start (a reset that started earlier may not have covered them).
        var gen = Volatile.Read(ref _failGen);
        Interlocked.Increment(ref _epoch);
        var old = Interlocked.Exchange(ref _all, new CancellationTokenSource());
        old.Cancel();
        long seen;
        while ((seen = Volatile.Read(ref _cleanGen)) < gen
               && Interlocked.CompareExchange(ref _cleanGen, gen, seen) != seen)
        {
        } // only a full reset clears the flag
    }

    /// <summary>
    /// Removes the profile entry for a specific (user, stamp), WITHOUT
    /// touching the stamp itself.
    /// </summary>
    /// <remarks>
    /// ⛔ Unlike a role change (where the stamp is rotated deliberately and immediately
    /// logs the session out — FR-6.7), the goal here is the opposite: let THIS SAME session
    /// see a fresh grant without touching authentication. The session key and the profile
    /// cache key are both "user + stamp", but the session checks the stamp in the
    /// cookie, while the cache only in <see cref="IMemoryCache"/>; removing the second
    /// without changing the first does not affect the session at all.
    /// </remarks>
    /// <param name="userId">User whose profile is stale.</param>
    /// <param name="securityStamp">The user's current stamp.</param>
    /// <param name="groupsFingerprint">
    /// Group fingerprint of the SAME entry that <see cref="GetOrCreateAsync"/> stored
    /// (`Q-187`) — without it the reset would target an empty variant of the key,
    /// while the real entry (with groups) would stay untouched until the TTL expires.
    /// </param>
    public void Evict(int userId, string securityStamp, string groupsFingerprint)
        => memory.Remove(Key(userId, securityStamp, groupsFingerprint));

    /// <summary>Entry key; extracted so the key shape lives in one place.</summary>
    /// <summary>
    /// Profile key.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <param name="securityStamp">Security stamp: a role change invalidates the session immediately.</param>
    /// <param name="groupsFingerprint">
    /// Group fingerprint from the token; empty — the profile was built without group
    /// assignments.
    /// </param>
    /// <remarks>
    /// ⚠ The group fingerprint must be part of the key (`P-02`). The same
    /// user has DIFFERENT profiles depending on whether we have their token:
    /// their own session sees roles assigned to an AD group, while an admin view
    /// and simulation do not. A shared key would give one of them
    /// the other's profile.
    /// </remarks>
    // ⛔ Q-222 (audit): no default parameter value — the comment above directly
    // says "REQUIRED" (P-02, the same invariant that Q-187 already fixed
    // as a security defect), and an optional parameter allowed ANY
    // future call to silently omit it and get someone else's profile from the
    // cache. All three current calls pass it explicitly anyway — this breaks nothing,
    // it only closes the path for a new call that forgets.
    public static string Key(int userId, string securityStamp, string groupsFingerprint)
        => $"access:{userId}:{securityStamp}:{groupsFingerprint}";
}
