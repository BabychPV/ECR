// src/Ecr.Infrastructure/Notifications/NotificationDispatcher.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// Dispatches an event through channels by the "event × channel" rule matrix (<c>BE-34</c>).
/// </summary>
/// <remarks>
/// ⛔ The failure of ONE channel does not fail the job and does not block the others: notifications are not
/// transactional, and an unavailable webhook is not a reason to abort the digest run. Each
/// attempt is wrapped separately, and its outcome goes into a log row.
///
/// ⛔ There is not a single silent skip: a channel without a sender, deduplication and
/// a transport failure are THREE different rows, not the absence of a row. A system that
/// is silent because it sent and a system that is silent because it had no one to send to look
/// the same from outside.
/// </remarks>
public sealed partial class NotificationDispatcher(
    INotificationDispatchStore store, IEnumerable<INotificationChannelSender> senders, IClock clock,
    ILogger<NotificationDispatcher>? logger = null)
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "NotificationDispatcher: канал {ChannelId} відмовив; кореляція {CorrelationId}.")]
    private static partial void LogChannelFailed(ILogger logger, int channelId, string correlationId, Exception exception);

    /// <summary>
    /// How often the same <c>EventKey</c> may go to the same channel.
    /// </summary>
    /// <remarks>
    /// Half an hour is a compromise of directive No. 15 (§2.1): an event that repeats
    /// every minute (collection failing on every tick) must not turn a channel into
    /// a ribbon of identical messages that gets muted together with the useful ones. The window
    /// is counted from the last SUCCESSFUL delivery, so a failed attempt does not silence
    /// the event for half an hour.
    /// </remarks>
    public static readonly TimeSpan DeduplicationWindow = TimeSpan.FromMinutes(30);

    /// <summary>Dispatches an event; returns how many went where.</summary>
    /// <param name="notification">The event.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<NotificationDispatchResult> DispatchAsync(
        NotificationEvent notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var plan = await store.GetPlanAsync(ct).ConfigureAwait(false);
        return await DispatchAsync(notification, [.. plan.TargetsOf(notification.Kind, notification.Severity)], ct).ConfigureAwait(false);
    }

    /// <summary>Dispatches an event of several lines: each channel gets one message, with the lines its rule lets through.</summary>
    /// <param name="kind">The event of the matrix.</param>
    /// <param name="severities">The seriousness of its lines.</param>
    /// <param name="from">The message with the lines of this seriousness and more.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<NotificationDispatchResult> DispatchAsync(
        NotificationEventKind kind, IReadOnlyCollection<NotificationSeverity> severities, Func<NotificationSeverity, NotificationEvent> from,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(severities);
        ArgumentNullException.ThrowIfNull(from);

        var plan = await store.GetPlanAsync(ct).ConfigureAwait(false);
        var reached = new HashSet<int>();
        var total = new NotificationDispatchResult(0, 0, 0);
        foreach (var severity in severities.Order())
        {
            // A rule lets through everything above its bound, so the first match is the lowest one of the channel.
            var targets = plan.TargetsOf(kind, severity).Where(c => reached.Add(c.Id)).ToList();
            if (targets.Count > 0)
            {
                var part = await DispatchAsync(from(severity), targets, ct).ConfigureAwait(false);
                total = new NotificationDispatchResult(total.Sent + part.Sent, total.Failed + part.Failed, total.Suppressed + part.Suppressed);
            }
        }

        return total;
    }

    private async Task<NotificationDispatchResult> DispatchAsync(
        NotificationEvent notification, List<NotificationChannel> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            // No rule for this event is not a configuration error but a normal
            // state of an environment where channels have not been created yet (§2.1 of directive No. 15).
            return new NotificationDispatchResult(0, 0, 0);
        }

        var now = clock.UtcNow;
        var since = now - DeduplicationWindow;
        var key = KeyOf(notification.EventKey);

        var sent = 0;
        var failed = 0;
        var suppressed = 0;

        foreach (var channel in targets)
        {
            if (await store.WasSentSinceAsync(channel.Id, key, since, ct).ConfigureAwait(false))
            {
                await AppendAsync(
                    channel,
                    notification,
                    key,
                    now,
                    NotificationDeliveryStatus.Suppressed,
                    StoredMessage.Encode(
                        "notify.delivery.duplicateSuppressed",
                        ("minutes", DeduplicationWindow.TotalMinutes.ToString("0", CultureInfo.InvariantCulture))),
                    ct)
                    .ConfigureAwait(false);

                suppressed++;
                continue;
            }

            var sender = senders.FirstOrDefault(s => s.Kind == channel.Kind);

            if (sender is null)
            {
                // ⚠ Precisely `Failed`, not silence: the channel is enabled, a rule for it
                // exists, and there is nothing to deliver with — a state that must be visible on
                // the deliveries screen, not only in code.
                await AppendAsync(
                    channel, notification, key, now, NotificationDeliveryStatus.Failed,
                    StoredMessage.Encode("notify.delivery.noSender", ("kind", channel.Kind)), ct)
                    .ConfigureAwait(false);

                failed++;
                continue;
            }

            var error = await TrySendAsync(sender, channel, notification, ct).ConfigureAwait(false);

            await AppendAsync(
                channel,
                notification,
                key,
                clock.UtcNow,
                error is null ? NotificationDeliveryStatus.Sent : NotificationDeliveryStatus.Failed,
                error,
                ct)
                .ConfigureAwait(false);

            if (error is null)
            {
                sent++;
            }
            else
            {
                failed++;
            }
        }

        return new NotificationDispatchResult(sent, failed, suppressed);
    }

    /// <summary>
    /// Sending of one attempt; returns the failure text or <c>null</c> on success.
    /// </summary>
    /// <remarks>
    /// ⛔ This is where the promise "the failure of one channel does not fail the job" is kept:
    /// the exception becomes a VALUE and goes into the log. Only cancellation flies up —
    /// an application stop is not a channel failure.
    /// </remarks>
    private async Task<string?> TrySendAsync(
        INotificationChannelSender sender,
        NotificationChannel channel,
        NotificationEvent notification,
        CancellationToken ct)
    {
        try
        {
            await sender
                .SendAsync(channel, new NotificationMessage(notification.Subject, notification.Body, notification.Text), ct)
                .ConfigureAwait(false);

            return null;
        }
        // ⚠ The condition `ct.IsCancellationRequested` is mandatory: an <c>OperationCanceledException</c>
        // WITHOUT the combined token is not an application stop but a transport timeout
        // (that is how <c>HttpClient</c> behaves), and it must land as a <c>Failed</c> row rather than
        // interrupt dispatching to the remaining channels.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A channel failure is a log row, not a run crash.
        catch (Exception error)
#pragma warning restore CA1031
        {
            // ⛔ Without a stack trace (FR-6.11): the text is visible in the maintenance interface.
            // ⛔ SEC (TIER2): without raw `error.Message` (webhook/SMTP: URL, host, login) —
            // the product's own exception as is, the rest — catalog code + correlation; the full
            // exception is in the server log.
            var correlationId = SafeErrorText.NewCorrelationId();
            if (!SafeErrorText.IsOwn(error))
            {
                LogChannelFailed(logger ?? NullLogger<NotificationDispatcher>.Instance, channel.Id, correlationId, error);
            }

            return SafeErrorText.For(error, correlationId, "the delivery");
        }
    }

    private Task AppendAsync(
        NotificationChannel channel,
        NotificationEvent notification,
        string key,
        DateTime at,
        NotificationDeliveryStatus status,
        string? error,
        CancellationToken ct)
        => store.AppendDeliveryAsync(
            new NotificationDelivery(at, channel.Id, notification.Kind, key, status, error), ct);

    /// <summary>
    /// Brings the key to what the log column accepts.
    /// </summary>
    /// <param name="eventKey">Event key.</param>
    /// <remarks>
    /// ⚠ An empty key would mean "no deduplication", which is why it is
    /// forbidden here rather than replaced with something by default.
    /// </remarks>
    private static string KeyOf(string eventKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);

        var trimmed = eventKey.Trim();

        return trimmed.Length > NotificationDelivery.EventKeyMaxLength
            ? trimmed[..NotificationDelivery.EventKeyMaxLength]
            : trimmed;
    }
}
