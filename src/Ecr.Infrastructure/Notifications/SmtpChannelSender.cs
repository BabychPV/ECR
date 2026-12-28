// src/Ecr.Infrastructure/Notifications/SmtpChannelSender.cs
using System.Text.Json;
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// Delivery to the <see cref="NotificationChannelKind.Smtp"/> channel over the process
/// transport (<see cref="INotificationSender"/>).
/// </summary>
/// <remarks>
/// ⛔ Until then the SMTP channel in the rule matrix produced a <c>Failed</c> row "sender not
/// registered": honest, but useless — a rule could be created for it, but
/// it could not go anywhere.
///
/// ⚠ The division of duties here is not obvious and is named deliberately. The SERVER takes the
/// process transport (<c>Smtp:Host</c>, <c>Smtp:From</c>, the secret by name —
/// `FR-6.11`), while the CHANNEL provides recipients and a subject. A separate <c>SmtpClient</c> per
/// channel would mean one more place where mail credentials live, and they
/// would be put there in plain text.
///
/// ✎ 2026-09-20: this paragraph used to explain why the sender IGNORES the channel's
/// <c>settings.host</c> and <c>settings.port</c>. Now there is nothing to ignore:
/// the contract has no such fields, and an attempt to save them is a <c>422</c>
/// (<c>NotificationChannelSettingsInput.NamesTransport</c>). Channels written
/// before the change are still read: extra members of the old JSON are skipped.
///
/// ⚠ A channel without recipients is a refusal, not silence: the dispatcher turns it into a
/// <c>Failed</c> row with this text, and the delivery log will show WHAT exactly
/// is not fully configured.
/// </remarks>
public sealed class SmtpChannelSender(
    INotificationSender transport, EcrDbContext? db = null, IUiStringCatalog? catalog = null,
    Ecr.Domain.Abstractions.IClock? clock = null,
    Microsoft.Extensions.Logging.ILogger<SmtpChannelSender>? logger = null)
    : INotificationChannelSender
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>An envelope of the failure reason for the delivery log (catalog key + channel name).</summary>
    private static string DeliveryError(string key, string channelName)
        => JobProgressMessageCodec.EncodeWithinLimit(
            new JobProgressMessageEnvelope(
                key, new Dictionary<string, string>(StringComparer.Ordinal) { ["channel"] = channelName }),
            "channel");

    /// <inheritdoc />
    public NotificationChannelKind Kind => NotificationChannelKind.Smtp;

    /// <inheritdoc />
    public async Task SendAsync(
        NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);

        if (!transport.IsConfigured)
        {
            // ⛔ T2-09: the reason goes into the delivery log once, without the reader's language — so an "key + parameters" envelope
            // (the reader resolves it in their language in `ListNotificationDeliveriesHandler`), not hard-coded Ukrainian text.
            throw new InvalidOperationException(DeliveryError("notifications.delivery.smtpNotConfigured", channel.Name));
        }

        var settings = SettingsOf(channel);

        var recipients = (settings.Recipients ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .ToList();

        // ⛔ The limit (probe) is on ALL recipients together: explicit ones first, the rest — to roles (review ent6 S3).
        var limit = message.RecipientLimit ?? int.MaxValue;

        if (recipients.Count > limit)
        {
            recipients = recipients.Take(limit).ToList();
        }

        var byRole = await RoleRecipientsAsync(channel, ct).ConfigureAwait(false);

        // ⚠ An address already in the explicit list does not land in a language group a second time: a person receives one email.
        var explicitSet = recipients.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = byRole
            .Where(r => explicitSet.Add(r.Email))
            .Take(Math.Max(0, limit - recipients.Count))
            .GroupBy(r => r.Language, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (explicitSet.Count == 0)
        {
            throw new NotificationNoRecipientsException(
                DeliveryError("notifications.delivery.smtpNoRecipients", channel.Name));
        }

        // Explicit addresses — in the default catalog language (the system does not know the recipient's language).
        if (recipients.Count > 0)
        {
            await transport
                .SendAsync(recipients, SubjectOf(settings, message), message.Body, ct)
                .ConfigureAwait(false);
        }

        foreach (var group in groups)
        {
            var (subject, body) = await RenderAsync(message, group.Key, ct).ConfigureAwait(false);

            await transport
                .SendAsync([.. group.Select(r => r.Email)], SubjectOf(settings, message with { Subject = subject }), body, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Subject and body in the recipient's language; without localized text or a catalog — as is.</summary>
    private async Task<(string Subject, string Body)> RenderAsync(
        NotificationMessage message, string language, CancellationToken ct)
    {
        if (message.Text is not { } text || catalog is null
            || string.Equals(language, Ecr.Application.Localization.UiStringResolver.DefaultLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return (message.Subject, message.Body);
        }

        var texts = await catalog.GetAsync(language, ct).ConfigureAwait(false);
        var strings = texts.Strings;
        var args = Ecr.Application.Localization.UiStringResolver.WithLocalizedPeriods(texts, text.Args);

        string Fill(string key)
            => args.Aggregate(
                strings.GetValueOrDefault(key, key),
                (acc, arg) => acc.Replace("{" + arg.Key + "}", arg.Value, StringComparison.Ordinal));

        return (Fill(text.SubjectKey), Fill(text.BodyKey));
    }

    /// <summary>
    /// Recipients by channel roles: active users with an email, the language — from the <c>language</c> setting
    /// (otherwise — the default catalog). ⚠ <c>User.ReceivesAlerts</c> is NOT required: the role was chosen by the
    /// administrator in the channel, the flag is a choice for the old <c>NotificationOutbox</c> queue.
    /// </summary>
    /// <remarks>
    /// ✎ fx-workflow-mail-silent (16.12): role holders WITHOUT email are not silent — one log row with numbers (holders N, without
    /// email M). Otherwise a "by roles" channel where nobody has an address looked like a channel without recipients.
    /// </remarks>
    private async Task<List<(string Email, string Language)>> RoleRecipientsAsync(
        NotificationChannel channel, CancellationToken ct)
    {
        var channelId = channel.Id;
        if (db is null)
        {
            return [];
        }

        var rows = await (
                from link in db.NotificationChannelRoles
                join a in db.RoleAssignments on link.RoleId equals a.RoleId
                join u in db.Users on a.UserId equals u.Id
                where link.ChannelId == channelId && u.IsActive
                select new { u.Id, u.Email, Assignment = a })
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

        // ✎ b27 (role-dates-mail): an assignment that is not yet/no longer in effect does not yield a recipient — the same rule as in the access profile
        // (`RoleValidityCalendar`: a day in the project time zone of the scope, bounds inclusive).
        var calendar = await Security.RoleValidityZones.LoadAsync(db, (clock ?? new SystemClock()).UtcNow, ct).ConfigureAwait(false);
        var holders = rows
            .Where(r => calendar.IsEffective(r.Assignment))
            .Select(r => new { r.Id, Email = r.Email?.Trim() })
            .Distinct().OrderBy(u => u.Id).ToList();
        var users = holders
            .Where(u => !string.IsNullOrEmpty(u.Email))
            .Select(u => new { u.Id, Email = u.Email! })
            .ToList();

        var withoutEmail = holders.Select(h => h.Id).Distinct().Count() - users.Select(u => u.Id).Distinct().Count();
        if (withoutEmail > 0 && logger is not null)
        {
            LogRoleHoldersWithoutEmail(logger, channel.Name, holders.Select(h => h.Id).Distinct().Count(), withoutEmail);
        }

        var ids = users.Select(u => u.Id).ToList();
        var prefs = await db.UserPreferences.AsNoTracking()
            .Where(p => p.Key == "language" && ids.Contains(p.UserId))
            .ToDictionaryAsync(p => p.UserId, p => p.ValueJson, ct).ConfigureAwait(false);

        return [.. users.Select(u => (u.Email, LanguageOf(prefs.GetValueOrDefault(u.Id))))];
    }

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, string, int, int, Exception?> RoleHoldersWithoutEmail =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, int, int>(
            Microsoft.Extensions.Logging.LogLevel.Information,
            new Microsoft.Extensions.Logging.EventId(4510, "RoleHoldersWithoutEmail"),
            "Канал пошти «{Channel}»: носіїв ролей {Holders}, без пошти {WithoutEmail} — їм лист не піде.");

    private static void LogRoleHoldersWithoutEmail(
        Microsoft.Extensions.Logging.ILogger logger, string channel, int holders, int withoutEmail)
        => RoleHoldersWithoutEmail(logger, channel, holders, withoutEmail, null);

    /// <summary>Language from the <c>language</c> setting (a JSON string); missing or corrupted — the default catalog language.</summary>
    /// <remarks>✎ D-451: shared with the sheet's addressed emails (<c>SheetWorkflowMailStore</c>) — one rule for the recipient's language.</remarks>
    internal static string LanguageOf(string? valueJson)
    {
        try
        {
            return valueJson is null ? Ecr.Application.Localization.UiStringResolver.DefaultLanguage
                : JsonSerializer.Deserialize<string>(valueJson) is { Length: > 0 } l ? l
                : Ecr.Application.Localization.UiStringResolver.DefaultLanguage;
        }
        catch (JsonException)
        {
            return Ecr.Application.Localization.UiStringResolver.DefaultLanguage;
        }
    }

    /// <summary>Non-secret channel parameters; corrupted JSON — empty.</summary>
    /// <param name="channel">Channel.</param>
    /// <remarks>
    /// ⚠ A corrupted <c>SettingsJson</c> is NOT silently swallowed here, unlike the
    /// Teams card title: without recipients there is nowhere to send, so the check of the empty list
    /// will fire next and the channel will get a named refusal.
    /// </remarks>
    private static NotificationChannelSettings SettingsOf(NotificationChannel channel)
    {
        try
        {
            return JsonSerializer.Deserialize<NotificationChannelSettings>(channel.SettingsJson, Json)
                   ?? new NotificationChannelSettings();
        }
        catch (JsonException)
        {
            return new NotificationChannelSettings();
        }
    }

    /// <summary>Email subject: the channel title ahead of the event subject.</summary>
    /// <param name="settings">Channel parameters.</param>
    /// <param name="message">Message.</param>
    /// <remarks>
    /// ⚠ The same <c>title</c> as in the Teams card. A separate "subject prefix" field
    /// would mean two captions for one channel in different transports — and sooner or
    /// later they would diverge.
    /// </remarks>
    private static string SubjectOf(NotificationChannelSettings settings, NotificationMessage message)
        => string.IsNullOrWhiteSpace(settings.Title)
            ? message.Subject
            : $"{settings.Title!.Trim()}: {message.Subject}";
}
