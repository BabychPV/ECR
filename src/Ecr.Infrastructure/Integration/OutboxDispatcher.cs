// src/Ecr.Infrastructure/Integration/OutboxDispatcher.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Integration;

/// <summary>
/// Sends the <c>itg.NotificationOutbox</c> queue — both from the digest and outside it.
/// </summary>
/// <remarks>
/// ⛔ Extracted from <c>NotificationJob</c> because there became two senders.
/// The failure digest runs on a schedule (hourly), while a source's refusal of
/// authentication must go out IMMEDIATELY (<c>H-20</c>, <c>D-125</c>): waiting
/// an hour for an alert that collection does not work at all would lose the overnight
/// run. There cannot be two copies of "how exactly mail is sent": they
/// would diverge in what is hardest to notice — who did NOT get the email.
///
/// ⚠ "Not configured" and "not delivered" are <b>different states</b>. Without a sender
/// events are not marked as failed: they wait, which is why configuring
/// the transport does not require recreating the events.
///
/// ⛔ Q-241: precisely because there are TWO senders and they are NOT serialized among
/// themselves (`NotificationJob` on a schedule and `CollectionJob.AlertAuthenticationAsync`
/// immediately, each source is a separate Quartz `JobKey`, so `[DisallowConcurrentExecution]`
/// and `SqlDistributedLock` — both tied to the job, not to the sending
/// — do not serialize DIFFERENT sources among themselves), one expired credential
/// pair for PI AF fails authentication on N source entities in ONE tick
/// — and N `FlushAsync` calls previously read the same batch of `Pending` rows
/// into memory and sent the same email N times. The claim below (`Pending`
/// → `Sending` in ONE atomic `UPDATE` with the predicate `State == "Pending"`)
/// solves this at the level of the query itself: a row another
/// call managed to take simply does not fall under the update. Chosen deliberately INSTEAD of
/// serializing through a shared `SqlDistributedLock` (a resource such as
/// `Ecr.Outbox.Flush`) — that one currently does NOT block (`@LockTimeout = 0`), and a skip
/// would skip the IMMEDIATE `H-20` alert until the next hourly tick,
/// turning "immediately" into "in an hour"; making the lock blocking would mean
/// either a new wait parameter in `SqlDistributedLock` (a change affecting
/// `StartupSequence` and `QuartzJobAdapter` too), or a silent "skipped" in
/// EXACTLY the place where FV-11.3 requires the opposite. An atomic `UPDATE`
/// has neither of these compromises: no waiting, no change to the
/// existing lock mechanism.
///
/// ⛔ Q-241 (continued): the claim itself was right, but the ORDER
/// "send → mark" was not, and the atomic claim did not save it.
/// Three mistakes, each of which on its own gave a SECOND email for the same
/// event:
/// <list type="number">
/// <item><b>One commit for the whole batch.</b> <c>MarkSent</c> changed the entity
/// only in memory, and <c>SaveChangesAsync</c> stood ONCE — after the loop over 200
/// events. A process stopped in the middle of a batch (and <see cref="OperationCanceledException"/>
/// here deliberately goes up) left all already delivered emails in the
/// <c>Sending</c> state: there was no record of them anywhere, and the next run
/// after the lease expired honestly sent them again. Now the result of each
/// event is committed IMMEDIATELY after its send.</item>
/// <item><b>A lease shorter than the batch.</b> <see cref="ClaimTimeout"/> is 10
/// minutes, while the worst-case batch duration is <see cref="MaxPerRun"/> × the SMTP
/// timeout (30 s in <see cref="SmtpNotificationSender"/>) ≈ 100 minutes. So the
/// sender ROUTINELY kept sending emails after its claim had expired
/// and anyone else had the right to take the same rows.
/// We chose to bound the BATCH (<see cref="BatchBudget"/>) rather than lengthen the lease:
/// a long lease would hide the events of a killed process for just as long, and
/// "a batch lasts no longer than the lease" stays true even when
/// <see cref="MaxPerRun"/> or the transport timeout changes.</item>
/// <item><b>The write was not checked against the claim.</b> An expired
/// sender overwrote with its own <c>SaveChangesAsync</c> the fresh claim of
/// someone who had legitimately taken the row. Now EVERY result write goes
/// <c>UPDATE … WHERE ClaimToken = @token</c>: the claim token works as
/// a concurrency marker, and zero updated rows means "the claim is no longer
/// mine" — the sender stops the batch rather than continuing to send someone else's.</item>
/// </list>
///
/// ⚠ The honesty boundary: this queue does NOT give "exactly once" and cannot. If the
/// process is interrupted (or the claim expired) between "SMTP accepted the email" and
/// writing <c>Sent</c>, the event returns to the queue and goes out A SECOND time: recalling an
/// email accepted by the mail server is impossible in principle. The guarantee is
/// <b>at-least-once</b>, and the duplicate window is narrowed to the single event that is
/// in flight, instead of a whole batch.
/// </remarks>
public sealed partial class OutboxDispatcher(
    EcrDbContext db, IClock clock, INotificationSender sender, ILogger<OutboxDispatcher>? logger = null,
    TimeSpan? pendingExpiry = null)
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OutboxDispatcher: відправка події {EventId} не вдалася; кореляція {CorrelationId}.")]
    private static partial void LogSendFailed(ILogger logger, long eventId, string correlationId, Exception exception);

    /// <summary>fx-notify-outbox-retry: how long an email may wait in <c>Pending</c> before becoming <c>Failed</c> (7 days by default).</summary>
    public static readonly TimeSpan DefaultPendingExpiry = TimeSpan.FromDays(7);

    /// <summary>How long an email may wait in <c>Pending</c> (from settings; by default <see cref="DefaultPendingExpiry"/>).</summary>
    public TimeSpan PendingExpiry { get; } = pendingExpiry ?? DefaultPendingExpiry;

    /// <summary>How many events to send per run.</summary>
    /// <remarks>
    /// The job runs hourly. Two hundred emails at a time is the limit beyond which
    /// the mail server starts to consider us a mass mailer.
    /// </remarks>
    public const int MaxPerRun = 200;

    /// <summary>After how many attempts to stop trying.</summary>
    /// <remarks>
    /// Five attempts is five hours. Longer would mean that unavailable mail
    /// knocks on a dead server hourly for weeks.
    /// </remarks>
    public const int MaxAttempts = 5;

    /// <summary>
    /// D-9: minimum pause between failed attempts. A bit less than an hour between digest runs (NotificationJob),
    /// so that the hourly tick does not skip it; "send now" (OutboxFlushJob) does not pick up a row in the pause.
    /// </summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(50);

    /// <summary>
    /// How long a claim (<c>Sending</c>) stays valid before
    /// it is considered stuck and the event is returned to the queue.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-241: without this bound, a claim without a matching return
    /// would turn one interrupted run (a process killed in the middle of an SMTP call)
    /// into an event that vanished in the <c>Sending</c> state FOREVER — exactly the defect
    /// for which the queue exists at all (`P-13`). Ten minutes is with a large
    /// margin more than the time of one SMTP call (seconds) and much less
    /// than the hour between digest runs: a stuck claim is returned
    /// to the queue well before the next tick, not after it.
    /// </remarks>
    public static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a batch is allowed to send before returning the remainder
    /// to the queue.
    /// </summary>
    /// <remarks>
    /// ⛔ Without this bound a batch lasted up to <see cref="MaxPerRun"/> × the SMTP
    /// timeout (200 × 30 s ≈ 100 min) — ten times longer than
    /// <see cref="ClaimTimeout"/>. The sender kept sending emails under a
    /// claim that had ALREADY expired, i.e. under rows that another sender
    /// at that moment had every right to take and send again.
    ///
    /// ⚠ Seven minutes, not ten: between the budget check and the end of sending
    /// one more transport call fits. A three-minute margin comfortably
    /// covers the 30-second SMTP timeout, so the last send of a batch
    /// finishes INSIDE the lease, not at its edge.
    ///
    /// ⚠ The BATCH is bounded, rather than the lease lengthened: a longer lease would hide the events of a crashed process
    /// for just as long — and the lease exists
    /// precisely for them.
    /// </remarks>
    public static readonly TimeSpan BatchBudget = TimeSpan.FromMinutes(7);

    /// <summary>
    /// Sends the notification queue.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were sent and how many remain pending (`Pending`) in the whole queue.</returns>
    public Task<(int Sent, int Pending)> FlushAsync(CancellationToken ct)
        => FlushAsync(onlyEventCode: null, ct);

    /// <summary>
    /// Sends the notification queue — optionally only events of one kind.
    /// </summary>
    /// <param name="onlyEventCode">
    /// The code of the event to send; <c>null</c> — the whole queue. The immediate alert
    /// (<c>CollectionJob</c>) passes its own code: its call must not burn the attempts
    /// of other events (J1-01) — with mail unavailable, every full run did
    /// <c>Attempts++</c> on all <c>Pending</c>, and digests became <c>Failed</c> within minutes.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were sent and how many remain pending (`Pending`) in the whole queue.</returns>
    public async Task<(int Sent, int Pending)> FlushAsync(string? onlyEventCode, CancellationToken ct)
    {
        var now = clock.UtcNow;

        // ⛔ A claim stuck longer than the bound — a process that crashed in the middle of
        // sending. We return it to the queue BEFORE trying to take a new batch: otherwise
        // the stuck event stays invisible until the next call.
        await ReclaimStaleAsync(now, ct).ConfigureAwait(false);

        // fx-notify-outbox-retry: an email not delivered within PendingExpiry (transport not configured, no recipients),
        // becomes Failed with a reason code rather than hanging Pending forever; visible in Health/the log as Failed.
        await ExpireStaleAsync(now, ct).ConfigureAwait(false);

        if (!sender.IsConfigured)
        {
            return (0, await PendingCountAsync(ct).ConfigureAwait(false));
        }

        var claim = await ClaimBatchAsync(now, onlyEventCode, ct).ConfigureAwait(false);

        if (claim.Items.Count == 0)
        {
            return (0, await PendingCountAsync(ct).ConfigureAwait(false));
        }

        // ⚠ Recipients are DATA, not configuration (`D-125`): a flag on
        // users with a filled-in email. A list in environment variables would have to be
        // changed by a deployment every time someone goes on vacation.
        var subscribers = await db.Users
            .AsNoTracking()
            .Where(u => u.ReceivesAlerts && u.IsActive && u.Email != null)
            .Select(u => u.Email!)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var sent = 0;

        // ⛔ The batch must finish INSIDE its own claim: anything
        // sent after this bound is sent under a row that another
        // sender already has the right to take (see `BatchBudget`).
        var deadline = now + BatchBudget;

        foreach (var item in claim.Items)
        {
            if (clock.UtcNow >= deadline)
            {
                // ⛔ The remainder returns to the queue IMMEDIATELY, rather than hanging in
                // `Sending` until the lease expires: otherwise the batch bound would simply
                // have replaced a duplicate with a ten-minute delay.
                await ReleaseUnsentAsync(claim.Token, ct).ConfigureAwait(false);
                break;
            }

            // ⚠ The event's recipients override the general ones: an event may be
            // targeted (for example, to the author), and then sending it to everyone is noise.
            var explicitTo = (item.Recipients ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var recipients = explicitTo.Length > 0 ? explicitTo : [.. subscribers];

            if (recipients.Length == 0)
            {
                // ⛔ An event without a recipient is not "sent nowhere": it is
                // marked failed with a reason. Otherwise it would vanish and
                // nobody would learn that no recipients were set.
                item.MarkFailed(
                    StoredMessage.Encode("notify.delivery.noRecipients"),
                    MaxAttempts,
                    clock.UtcNow + RetryDelay);

                if (!await PersistAsync(item, claim.Token, ct).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            try
            {
                await sender.SendAsync(recipients, item.Subject, item.Body, ct).ConfigureAwait(false);
                item.MarkSent(clock.UtcNow);
                sent++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Application.Notifications.NotificationPartiallyDeliveredException partial)
            {
                // ⛔ J1-03: the email already went to the remaining recipients — a retry would send it to them a second time
                // (up to MaxAttempts copies). The event is `Sent`, the rejected addresses are in the error text.
                item.MarkPartiallySent(
                    clock.UtcNow,
                    "Доставлено частково: поштовий сервер відхилив адреси — "
                    + string.Join(", ", partial.Rejected) + ".");
                sent++;
            }
            catch (Exception error)
            {
                // ⛔ Text without a stack trace (FV-6.11): it is visible in the maintenance
                // interface.
                // ⛔ SEC (TIER2): without raw `error.Message` (SMTP: server name/address,
                // login, host from a connection error) — the product's own exception as is, the rest —
                // catalog code + correlation; the full exception is in the server log.
                var correlationId = SafeErrorText.NewCorrelationId();
                if (!SafeErrorText.IsOwn(error))
                {
                    LogSendFailed(logger ?? NullLogger<OutboxDispatcher>.Instance, item.Id, correlationId, error);
                }

                item.MarkFailed(
                    SafeErrorText.For(error, correlationId, "the delivery"), MaxAttempts, clock.UtcNow + RetryDelay);
            }

            // ⛔ Commit IMMEDIATELY, before the next send. Previously there was
            // nothing here, and the single `SaveChangesAsync` stood after the loop: a batch of
            // two hundred events was interrupted by a process kill — and all already DELIVERED
            // emails stayed in the database as `Sending`, i.e. the next run
            // sent them a second time.
            // ⛔ D-13: the result of an email already accepted by SMTP is committed with a NON-cancellable token. With a
            // cancellable one, a normal service stop right after sending threw OperationCanceledException
            // before the UPDATE: the row stayed `Sending`, ReclaimStaleAsync returned it to the queue — and the email went
            // a second time. The UPDATE is one row, milliseconds; the `deadline`/`ct` check on the next iteration remains.
            if (!await PersistAsync(item, claim.Token, CancellationToken.None).ConfigureAwait(false))
            {
                // ⛔ Zero updated rows = the claim is no longer ours (another
                // sender took the expired row). The rest of the batch is no longer
                // ours either, and continuing would mean sending what he is already
                // sending.
                break;
            }
        }

        return (sent, await PendingCountAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Claims a batch: atomically moves <c>Pending</c> → <c>Sending</c>
    /// exactly the rows that were REALLY <c>Pending</c> at the moment the
    /// <c>UPDATE</c> executed — otherwise two simultaneous senders read the same
    /// batch of <c>Pending</c> rows into memory and send the same email
    /// twice (Q-241).
    /// </summary>
    /// <remarks>
    /// ⛔ The claim is in TWO steps deliberately. The first is an ordinary <c>SELECT</c>
    /// that determines the CANDIDATES (by <c>CreatedAt</c>, up to <see cref="MaxPerRun"/>
    /// rows). The second is <c>ExecuteUpdateAsync</c>, executed as ONE
    /// SQL statement with the predicate <c>State == "Pending"</c> in the
    /// <c>WHERE</c> itself: a row that a concurrent call managed to take first
    /// (and already changed to <c>Sending</c>) simply does not fall under the update —
    /// atomicity comes from this, not from the calls somehow coordinating
    /// among themselves.
    ///
    /// ⚠ The claim token (<see cref="NotificationOutboxItem.ClaimToken"/>,
    /// unique per call) — so that after the <c>UPDATE</c> we can unambiguously
    /// fetch EXACTLY the rows that this call took. Matching by a timestamp
    /// would be fragile: <c>datetime2(3)</c> rounds the value on
    /// save, and what stayed in a .NET variable may not match
    /// bit for bit what comes back from the database.
    /// </remarks>
    private async Task<(Guid Token, List<NotificationOutboxItem> Items)> ClaimBatchAsync(
        DateTime now, string? onlyEventCode, CancellationToken ct)
    {
        var candidateIds = await db.NotificationOutbox
            .Where(n => n.State == "Pending" && (n.NextAttemptAt == null || n.NextAttemptAt <= now)
                        && (onlyEventCode == null || n.EventCode == onlyEventCode))
            .OrderBy(n => n.CreatedAt)
            .Take(MaxPerRun)
            .Select(n => n.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var token = Guid.NewGuid();

        if (candidateIds.Count == 0)
        {
            return (token, []);
        }

        var claimedCount = await db.NotificationOutbox
            .Where(n => candidateIds.Contains(n.Id) && n.State == "Pending")
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(n => n.State, "Sending")
                    .SetProperty(n => n.ClaimedAt, now)
                    .SetProperty(n => n.ClaimToken, token),
                ct)
            .ConfigureAwait(false);

        if (claimedCount == 0)
        {
            // The whole candidate batch has already been taken by someone else between the first SELECT
            // and this UPDATE — not an error, there is simply nothing for this
            // call to send.
            return (token, []);
        }

        // ⚠ `AsNoTracking` deliberately: the result of each event is written by
        // `PersistAsync` — a separate `UPDATE` with a claim token check.
        // Tracked entities would mean a second, UNchecked write path
        // (`SaveChangesAsync`), exactly the one by which an expired sender
        // overwrote someone else's fresh claim.
        var items = await db.NotificationOutbox
            .AsNoTracking()
            .Where(n => n.ClaimToken == token)
            .OrderBy(n => n.CreatedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return (token, items);
    }

    /// <summary>
    /// Commits the result of ONE event — and only while the claim belongs
    /// to this call.
    /// </summary>
    /// <param name="item">The event with the domain transition already applied.</param>
    /// <param name="token">The claim token of this call.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> if the claim has already been taken over by another sender.</returns>
    /// <remarks>
    /// ⛔ <c>WHERE ClaimToken = @token</c> is precisely the concurrency marker that
    /// did not exist before: <c>ReclaimStaleAsync</c> in another call nulls the token
    /// of an expired row, so this <c>UPDATE</c> will not find it and
    /// will return 0. Without this check the write went through unconditionally and erased state
    /// that another sender was handling at that moment.
    ///
    /// ⚠ The state is computed by the domain entity (<c>MarkSent</c>/<c>MarkFailed</c>), not by
    /// this method: the rules "how many attempts until Failed" and "return to Pending
    /// if attempts remain" must live in one place.
    /// </remarks>
    private async Task<bool> PersistAsync(
        NotificationOutboxItem item, Guid token, CancellationToken ct)
    {
        var updated = await db.NotificationOutbox
            .Where(n => n.Id == item.Id && n.ClaimToken == token)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(n => n.State, item.State)
                    .SetProperty(n => n.SentAt, item.SentAt)
                    .SetProperty(n => n.Attempts, item.Attempts)
                    .SetProperty(n => n.Error, item.Error)
                    .SetProperty(n => n.NextAttemptAt, item.NextAttemptAt)
                    .SetProperty(n => n.ClaimedAt, (DateTime?)null)
                    .SetProperty(n => n.ClaimToken, (Guid?)null),
                ct)
            .ConfigureAwait(false);

        return updated == 1;
    }

    /// <summary>
    /// Returns to the queue the not-yet-sent remainder of THIS claim.
    /// </summary>
    /// <remarks>
    /// ⚠ Filter by token, not by time: rows this call has already managed
    /// to commit have no token, so exactly what was not sent
    /// falls under the return.
    /// </remarks>
    private Task<int> ReleaseUnsentAsync(Guid token, CancellationToken ct)
        => db.NotificationOutbox
            .Where(n => n.ClaimToken == token && n.State == "Sending")
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(n => n.State, "Pending")
                    .SetProperty(n => n.ClaimedAt, (DateTime?)null)
                    .SetProperty(n => n.ClaimToken, (Guid?)null),
                ct);

    /// <summary>Returns to the queue claims older than <see cref="ClaimTimeout"/>.</summary>
    private async Task ReclaimStaleAsync(DateTime now, CancellationToken ct)
    {
        var threshold = now - ClaimTimeout;

        await db.NotificationOutbox
            .Where(n => n.State == "Sending" && n.ClaimedAt != null && n.ClaimedAt < threshold)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(n => n.State, "Pending")
                    .SetProperty(n => n.ClaimedAt, (DateTime?)null)
                    .SetProperty(n => n.ClaimToken, (Guid?)null),
                ct)
            .ConfigureAwait(false);
    }

    private Task<int> ExpireStaleAsync(DateTime now, CancellationToken ct)
    {
        var threshold = now - PendingExpiry;
        var error = StoredMessage.Encode("notify.delivery.expired");
        return db.NotificationOutbox
            .Where(n => n.State == "Pending" && n.CreatedAt < threshold)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(n => n.State, "Failed")
                    .SetProperty(n => n.Error, error)
                    .SetProperty(n => n.NextAttemptAt, (DateTime?)null),
                ct);
    }

    private Task<int> PendingCountAsync(CancellationToken ct)
        => db.NotificationOutbox.CountAsync(n => n.State == "Pending", ct);
}
