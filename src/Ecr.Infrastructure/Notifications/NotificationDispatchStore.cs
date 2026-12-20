// src/Ecr.Infrastructure/Notifications/NotificationDispatchStore.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// Dispatch data over <see cref="EcrDbContext"/> with a configuration cache by
/// revision (<c>BE-34</c>).
/// </summary>
/// <remarks>
/// The cache is built with the same technique as <c>MetadataCache</c> and
/// <c>RegistryEntryCache</c> (D-16): the revision is PART OF THE KEY, so there is no explicit
/// invalidation at all. A changed configuration gives a different key, and the next
/// run simply reads by it; the old entry lives out its life and disappears.
/// </remarks>
public sealed class NotificationDispatchStore(EcrDbContext db, IMemoryCache memory) : INotificationDispatchStore
{
    /// <summary>
    /// Ceiling of rules in the snapshot: the "event × channel" matrix, i.e. five events for
    /// each of <see cref="NotificationStore.MaxChannels"/> channels (events — as many as in the enum).
    /// </summary>
    public static readonly int MaxRules = NotificationStore.MaxChannels * Enum.GetValues<NotificationEventKind>().Length;

    /// <summary>
    /// Snapshot lifetime ceiling.
    /// </summary>
    /// <remarks>
    /// ⚠ Not for freshness — the revision in the key holds that — but for memory and for
    /// one named gap: the probe below sees the appearance, disappearance,
    /// renaming and disabling of a channel or rule, but does NOT see a change of only
    /// the <see cref="NotificationRule.MinSeverity"/> bound in an existing rule
    /// (that table has neither a timestamp nor a <c>rowversion</c>). Such
    /// an edit reaches the sender within this minute, not instantly.
    /// </remarks>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public async Task<NotificationDispatchPlan> GetPlanAsync(CancellationToken ct)
    {
        var revision = await RevisionAsync(ct).ConfigureAwait(false);
        var key = CacheKey(revision);

        if (memory.TryGetValue(key, out NotificationDispatchPlan? cached) && cached is not null)
        {
            return cached;
        }

        var plan = await LoadAsync(revision, ct).ConfigureAwait(false);

        memory.Set(key, plan, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime });

        return plan;
    }

    /// <inheritdoc />
    public Task<bool> WasSentSinceAsync(int channelId, string eventKey, DateTime since, CancellationToken ct)
        => db.NotificationDeliveries
            .AsNoTracking()
            .AnyAsync(
                d => d.ChannelId == channelId
                     && d.EventKey == eventKey
                     && d.Status == NotificationDeliveryStatus.Sent
                     && d.At >= since,
                ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Commit IMMEDIATELY, row by row: the delivery log must survive a crash
    /// in the middle of dispatching across channels — otherwise only those attempts after which
    /// the process survived to the end would be visible.
    /// </remarks>
    public async Task AppendDeliveryAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        db.NotificationDeliveries.Add(delivery);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Configuration snapshot key.</summary>
    /// <param name="revision">Revision mark.</param>
    public static string CacheKey(string revision) => $"notifications:plan:{revision}";

    /// <summary>
    /// Configuration revision — in ONE query.
    /// </summary>
    /// <remarks>
    /// ⛔ The probe is deliberately NOT cached. Caching it would mean that a channel disabled by
    /// the administrator keeps sending for some time — exactly the behaviour that the revision in the key
    /// saves us from. The query itself is four aggregates without reading
    /// rows.
    /// </remarks>
    private async Task<string> RevisionAsync(CancellationToken ct)
    {
        var probe = await db.NotificationChannels
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Channels = g.Count(),
                Latest = (DateTime?)g.Max(c => c.ModifiedAt),
                Rules = db.NotificationRules.Count(),
                EnabledRules = db.NotificationRules.Count(r => r.IsEnabled),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // No channels — no dispatch; a separate mark so that an empty
        // configuration does not share a key with any other.
        return probe is null
            ? "empty"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{probe.Channels}:{probe.Latest:O}:{probe.Rules}:{probe.EnabledRules}");
    }

    /// <summary>
    /// Reads channels and rules IN FULL, including disabled ones.
    /// </summary>
    /// <param name="revision">The mark under which the snapshot goes into the cache.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ An "enabled only" filter here would be a SECOND place of the same rule:
    /// it is already known by <c>NotificationDispatchPlan.TargetsOf</c> and
    /// <c>NotificationRule.Matches</c>.
    /// </remarks>
    private async Task<NotificationDispatchPlan> LoadAsync(string revision, CancellationToken ct)
    {
        var channels = await db.NotificationChannels
            .AsNoTracking()
            .OrderBy(c => c.Id)
            .Take(NotificationStore.MaxChannels)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var rules = await db.NotificationRules
            .AsNoTracking()
            .OrderBy(r => r.Id)
            .Take(MaxRules)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new NotificationDispatchPlan(revision, channels, rules);
    }
}
