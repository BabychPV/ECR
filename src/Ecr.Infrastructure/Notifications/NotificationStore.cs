// src/Ecr.Infrastructure/Notifications/NotificationStore.cs
using Ecr.Application.Common;
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Notifications;

/// <summary>Notification channels over <see cref="EcrDbContext"/>.</summary>
public sealed class NotificationStore(EcrDbContext db) : INotificationStore
{
    /// <summary>List ceiling: channels are a handful, but a query without a bound does not go to the database at all.</summary>
    public const int MaxChannels = 200;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ fx-workflow-mail-silent (16.12): one aggregate query; the integration service record is not counted (it receives
    /// no emails). Whitespace as an address — "no mail".
    /// </remarks>
    public async Task<NotificationMailAudience> MailAudienceAsync(CancellationToken ct)
    {
        var counts = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.UserName != Domain.Entities.Security.User.IntegrationServiceUserName)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Active = g.Count(),
                WithoutEmail = g.Count(u => u.Email == null || u.Email.Trim() == string.Empty),
            })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new NotificationMailAudience(counts?.Active ?? 0, counts?.WithoutEmail ?? 0);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotificationChannel>> ListChannelsAsync(CancellationToken ct)
        => await db.NotificationChannels.AsNoTracking().OrderBy(c => c.Name).Take(MaxChannels)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<NotificationChannel?> FindChannelAsync(int id, CancellationToken ct)
        => db.NotificationChannels.FirstOrDefaultAsync(c => c.Id == id, ct);

    /// <inheritdoc />
    public Task<bool> IsChannelNameTakenAsync(string name, int? exceptChannelId, CancellationToken ct)
        => db.NotificationChannels.AnyAsync(c => c.Name == name && c.Id != (exceptChannelId ?? 0), ct);

    /// <inheritdoc />
    public void AddChannel(NotificationChannel channel) => db.NotificationChannels.Add(channel);

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListChannelRolesAsync(CancellationToken ct)
        => (await db.NotificationChannelRoles.AsNoTracking()
                .OrderBy(r => r.ChannelId).ThenBy(r => r.RoleId).Take(MaxChannelRoles).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(r => r.ChannelId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)[.. g.Select(r => r.RoleId)]);

    public async Task<IReadOnlyList<int>> ChannelRoleIdsAsync(int channelId, CancellationToken ct)
        => await db.NotificationChannelRoles.AsNoTracking().Where(r => r.ChannelId == channelId)
            .OrderBy(r => r.RoleId).Select(r => r.RoleId).ToListAsync(ct).ConfigureAwait(false);

    public Task<int> CountExistingRolesAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct)
        => db.Roles.CountAsync(r => roleIds.Contains(r.Id), ct);

    public async Task ReplaceChannelRolesAsync(int channelId, IReadOnlyCollection<int> roleIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleIds);

        var existing = await db.NotificationChannelRoles.Where(r => r.ChannelId == channelId)
            .ToListAsync(ct).ConfigureAwait(false);

        db.NotificationChannelRoles.RemoveRange(existing.Where(r => !roleIds.Contains(r.RoleId)));
        db.NotificationChannelRoles.AddRange(
            roleIds.Except(existing.Select(r => r.RoleId)).Select(id => new NotificationChannelRole(channelId, id)));
    }

    /// <inheritdoc />
    public async Task<int> RemoveChannelWithRulesAsync(NotificationChannel channel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(channel);

        var rules = await db.NotificationRules.Where(r => r.ChannelId == channel.Id).ToListAsync(ct).ConfigureAwait(false);
        db.NotificationRules.RemoveRange(rules);

        // ⚠ Explicit, not a cascade: the model has no cascades (Restrict everywhere).
        db.NotificationChannelRoles.RemoveRange(
            await db.NotificationChannelRoles.Where(r => r.ChannelId == channel.Id).ToListAsync(ct).ConfigureAwait(false));
        db.NotificationChannels.Remove(channel);

        return rules.Count;
    }

    /// <summary>Matrix ceiling: event kinds × <see cref="MaxChannels"/> channels.</summary>
    public static readonly int MaxRules =
        MaxChannels * Enum.GetValues<Ecr.Domain.Entities.Notifications.NotificationEventKind>().Length;

    /// <summary>Ceiling of "channel — role" links: 50 roles for each of <see cref="MaxChannels"/> channels.</summary>
    public const int MaxChannelRoles = MaxChannels * 50;

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotificationRule>> ListRulesAsync(CancellationToken ct)
        => await db.NotificationRules.OrderBy(r => r.EventKind).ThenBy(r => r.ChannelId).Take(MaxRules)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public void AddRule(NotificationRule rule) => db.NotificationRules.Add(rule);

    /// <inheritdoc />
    public void RemoveRules(IEnumerable<NotificationRule> rules) => db.NotificationRules.RemoveRange(rules);

    /// <inheritdoc />
    public async Task<PagedResult<NotificationDeliveryView>> ReadDeliveriesAsync(
        CursorRequest page, NotificationDeliveryFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(filter);

        // ⚠ The cursor goes DOWN (`Id < before`), because the order is descending too: the log
        // is read from the end. An empty cursor is `long.MaxValue`, not 0: with zero
        // the first page would always be empty (the same pitfall as
        // in `ConsistencyIssueReader`).
        var decoded = Cursor.Decode(page.Cursor);
        var before = decoded == 0 ? long.MaxValue : decoded;

        // ⚠ Local variables, not record fields in the expression: this way the condition becomes
        // a query parameter, and the plan does not depend on whether the filter is set.
        var channelId = filter.ChannelId;
        var status = filter.Status;

        // ⚠ We take one row more than the page — that is the "there is more" sign, without COUNT.
        var rows = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.Id < before)
            .Where(d => channelId == null || d.ChannelId == channelId)
            .Where(d => status == null || d.Status == status)
            .OrderByDescending(d => d.Id)
            .Take(page.Limit + 1)
            .Select(d => new
            {
                d.Id,
                d.At,
                d.ChannelId,
                d.EventKind,
                d.EventKey,
                d.Status,
                d.Error,

                // ⚠ A subquery, not a `Join`: there is deliberately no foreign key to the channel
                // (the log survives channel deletion), so the name here
                // may be absent — and that is not a data error.
                ChannelName = db.NotificationChannels
                    .Where(c => c.Id == d.ChannelId).Select(c => c.Name).FirstOrDefault(),
            })
            .ToListAsync(ct).ConfigureAwait(false);

        var items = rows.Take(page.Limit)
            .Select(r => new NotificationDeliveryView(
                r.Id, DateTime.SpecifyKind(r.At, DateTimeKind.Utc), r.ChannelId, r.ChannelName,
                r.EventKind, r.EventKey, r.Status, r.Error))
            .ToList();

        return new PagedResult<NotificationDeliveryView>(
            items,
            rows.Count > page.Limit ? Cursor.Encode(items[^1].Id) : null,
            TotalCount: null);
    }
}

/// <summary>A channel secret under DataProtection with its own purpose.</summary>
/// <remarks>
/// ⚠ A separate purpose: a secret blob cannot be decrypted by the cookie or
/// antiforgery protector, even though the key ring is shared (<c>MI-01</c>).
/// </remarks>
public sealed class DataProtectionNotificationSecretProtector(IDataProtectionProvider provider)
    : INotificationSecretProtector
{
    /// <summary>The protector purpose; the sender will decrypt with it as well (<c>BE-34</c>).</summary>
    public const string Purpose = "Ecr.Notifications.ChannelSecret.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    /// <inheritdoc />
    public byte[] Protect(string secret) => _protector.Protect(System.Text.Encoding.UTF8.GetBytes(secret));
}

/// <summary>SMTP password: a separate DataProtection purpose, not the one for channel secrets.</summary>
public sealed class SmtpPasswordProtector(IDataProtectionProvider provider) : ISmtpPasswordProtector
{
    public const string Purpose = "Ecr.Smtp.Password.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public byte[] Protect(string password) => _protector.Protect(System.Text.Encoding.UTF8.GetBytes(password));

    /// <summary>Decrypts the password; only the transport, never the API.</summary>
    /// <param name="blob">The encrypted blob from <c>sys_ecr.SmtpSettings</c>.</param>
    public string Unprotect(byte[] blob) => System.Text.Encoding.UTF8.GetString(_protector.Unprotect(blob));
}

public sealed class SmtpSettingsStore(EcrDbContext db) : ISmtpSettingsStore
{
    public Task<SmtpSettings?> FindAsync(CancellationToken ct)
        => db.SmtpSettings.FirstOrDefaultAsync(s => s.Id == SmtpSettings.SingletonId, ct);

    public void Add(SmtpSettings settings) => db.SmtpSettings.Add(settings);

    /// <inheritdoc />
    public Task<int> QueuedMailCountAsync(CancellationToken ct)
        => db.NotificationOutbox.CountAsync(n => n.State == "Pending", ct);
}
