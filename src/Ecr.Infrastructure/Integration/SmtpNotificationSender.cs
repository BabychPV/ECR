// src/Ecr.Infrastructure/Integration/SmtpNotificationSender.cs
using System.Globalization;
using System.Net;
using System.Net.Mail;
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Integration;

/// <summary>
/// Notification delivery by email (<c>D-124</c>, <c>D-263</c>).
/// </summary>
/// <remarks>
/// ⛔ The password from the process configuration is taken **only by secret name** via
/// <see cref="ISecretProvider"/> (`FR-6.11`); the password from admin settings is stored in the database ENCRYPTED
/// (DataProtection) and is decrypted here, at send time, never returning to the API.
///
/// ⚠ Effective settings: ENABLED and complete settings from the DB (<c>sys_ecr.SmtpSettings</c>)
/// take precedence over the process configuration (<c>Smtp:*</c>, which remains the fallback path).
/// The result is cached for <see cref="CacheTtl"/>; <see cref="Invalidate"/> (after PUT) resets the cache.
/// An unavailable DB is not a reason to silently send "from nothing": we fall back to configuration, and do not
/// cache this failure.
///
/// ⚠ Without `Host` and `From` set, the sender is **not considered configured** and the queue
/// keeps accumulating. This is not a configuration error but a normal state of an environment where
/// mail has not been connected yet; the job says so out loud in the digest, and events are not
/// marked failed.
///
/// ⚠ A send failure does **not lose** the message: the exception goes up, the job
/// counts the attempt and leaves the record in the queue (`FR-12.4a` — three attempts, then `Failed`).
/// Swallowing it here would mean "sent" for an email that does not exist.
/// </remarks>
public sealed class SmtpNotificationSender(
    IConfiguration configuration,
    ISecretProvider secrets,
    IServiceScopeFactory? scopes = null,
    SmtpPasswordProtector? protector = null,
    TimeProvider? time = null,
    ISmtpEndpointPolicy? endpointPolicy = null) : INotificationSender, ISmtpSettingsCache
{
    /// <summary>How long the effective settings snapshot is valid.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    /// <summary>Default port: submission with STARTTLS.</summary>
    private const int DefaultPort = 587;

    /// <summary>How long to wait for the server before considering the attempt failed.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Margin of the hard bound beyond the deadline.</summary>
    private static readonly TimeSpan HardStopGrace = TimeSpan.FromSeconds(5);

    private readonly ISecretProvider _secrets = secrets;
    private readonly SmtpPasswordProtector? _protector = protector;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ISmtpEndpointPolicy _endpointPolicy =
        endpointPolicy ?? new SmtpEndpointPolicy(new EndpointNetwork(configuration));
    private readonly object _gate = new();
    private Effective? _cached;
    private DateTimeOffset _expires;

    /// <inheritdoc />
    public bool IsConfigured => Current().IsConfigured;

    /// <summary>How many times the settings were read from the DB — for cache tests.</summary>
    public int DatabaseReads { get; private set; }

    /// <summary>
    /// The overall deadline of one send (connection, handshake, transfer). By default — the same
    /// <see cref="Timeout"/> that the queue and jobs rely on; tests set a shorter one.
    /// </summary>
    public TimeSpan SendDeadline { get; init; } = Timeout;

    /// <inheritdoc />
    public void Invalidate()
    {
        lock (_gate)
        {
            _cached = null;
        }
    }

    /// <inheritdoc />
    public async Task SendAsync(
        IReadOnlyList<string> recipients, string subject, string body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recipients);

        var settings = Current();

        if (!settings.IsConfigured)
        {
            throw new InvalidOperationException(
                "SMTP is not configured: set it in the admin settings or ECR_Smtp__Host and ECR_Smtp__From. Events stay in the queue.");
        }

        if (recipients.Count == 0)
        {
            throw new InvalidOperationException("No recipients determined.");
        }

        // ⛔ S4 (ent6): the direction policy applies to EVERY send (both a probe and the queue; the DB and the fallback Smtp:*):
        // old stored values with a non-standard port or a loopback host do not pass here.
        if (!_endpointPolicy.IsPortAllowed(settings.Port)
            || !await _endpointPolicy.IsHostAllowedAsync(settings.Host!, SmtpEndpointStrictness.IsStrict, ct).ConfigureAwait(false))
        {
            throw new SmtpEndpointForbiddenException();
        }

        using var message = new MailMessage
        {
            From = string.IsNullOrWhiteSpace(settings.FromName)
                ? new MailAddress(settings.From!)
                : new MailAddress(settings.From!, settings.FromName),
            Subject = subject,
            Body = body,
        };

        foreach (var recipient in recipients)
        {
            message.To.Add(recipient);
        }

        using var client = CreateClient(settings);

        // ⛔ R5-E1/E1-01: `SmtpClient.Timeout` applies ONLY to the synchronous `Send`; `SendMailAsync` without its own
        // deadline waits for a silent server (implicit TLS on 465, a half-open connection) indefinitely — and
        // with it `PeriodStateJob` under `DisallowConcurrentExecution`/applock: period transitions stand still.
        // So the deadline is a combined token (cancellation closes the connection) plus a hard `WaitAsync` bound in
        // case the transport does not hear the cancellation. When it fires — a `TimeoutException`: an ordinary
        // attempt failure (a `Failed` row / queue counter), not an application stop.
        try
        {
            await SendWithDeadlineAsync(token => client.SendMailAsync(message, token), SendDeadline, ct)
                .ConfigureAwait(false);
        }
        catch (SmtpFailedRecipientException failure)
        {
            // ⛔ J1-03: some recipients were rejected by the server at RCPT, but DATA went to the rest —
            // `SmtpClient` throws AFTER sending. An ordinary failure here would mean a retry to all
            // (up to MaxAttempts copies for those who already received the email). A refusal for ALL — as it was.
            if (AsPartialDelivery(failure, message.To.Count) is { } partial)
            {
                throw partial;
            }

            throw;
        }
    }

    /// <summary>
    /// Whether the recipient refusal is a PARTIAL delivery (the server accepted the email for at least one).
    /// </summary>
    /// <param name="failure">The <see cref="SmtpClient"/> failure.</param>
    /// <param name="recipientCount">How many recipients the email had.</param>
    /// <returns>A partial delivery exception; <c>null</c> — all rejected (the email did not go).</returns>
    /// <remarks>
    /// ⚠ <see cref="SmtpClient"/> throws BEFORE DATA only when ALL recipients are rejected; otherwise —
    /// after sending: <see cref="SmtpFailedRecipientException"/> for one rejected address,
    /// <see cref="SmtpFailedRecipientsException"/> for several.
    /// </remarks>
    internal static NotificationPartiallyDeliveredException? AsPartialDelivery(
        SmtpFailedRecipientException failure, int recipientCount)
    {
        ArgumentNullException.ThrowIfNull(failure);

        string[] rejected = failure is SmtpFailedRecipientsException { InnerExceptions.Length: > 0 } many
            ? [.. many.InnerExceptions.Select(e => e.FailedRecipient ?? "?")]
            : [failure.FailedRecipient ?? "?"];

        return rejected.Length < recipientCount ? new NotificationPartiallyDeliveredException(rejected) : null;
    }

    /// <summary>
    /// Runs <paramref name="send"/> for no longer than <paramref name="deadline"/>; exceeding it —
    /// <see cref="TimeoutException"/>, cancellation of <paramref name="ct"/> — <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="send">The send accepting the combined token.</param>
    /// <param name="deadline">Deadline.</param>
    /// <param name="ct">Stop token.</param>
    internal static async Task SendWithDeadlineAsync(
        Func<CancellationToken, Task> send, TimeSpan deadline, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(send);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(deadline);

        var sending = send(linked.Token);

        try
        {
            // Margin beyond the deadline: first let the soft cancellation fire (it closes the connection).
            await sending.WaitAsync(deadline + HardStopGrace, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested
                                       && error is OperationCanceledException or TimeoutException)
        {
            // OCE — the combined token fired; TimeoutException — the hard bound: the transport did not hear
            // the cancellation, we abandon the task (the client is closed by `using`), but its exception does not stay unobserved.
            Observe(sending);
            throw new TimeoutException(
                string.Create(CultureInfo.InvariantCulture, $"SMTP: the server did not respond within {deadline.TotalSeconds:0.#} s."),
                error);
        }
    }

    private static void Observe(Task task)
        => _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// A client for the effective settings. ⛔ S2 (ent6): without a login — only anonymous sending. Integrated
    /// authentication (<c>UseDefaultCredentials</c>, NTLM data of the service account) is NOT supported:
    /// from admin settings it would send the service's data to an arbitrary host. The same for the fallback <c>Smtp:*</c>.
    /// </summary>
    private SmtpClient CreateClient(Effective settings)
        => BuildClient(
            settings.Host, settings.Port, settings.StartTls, settings.User, () => settings.PasswordOf(this));

    /// <summary>Builds the client; open for testing the credentials state (without a network).</summary>
    /// <param name="host">Host.</param>
    /// <param name="port">Port.</param>
    /// <param name="startTls">Whether to enable STARTTLS.</param>
    /// <param name="user">Login; empty — anonymous.</param>
    /// <param name="password">Password (read only if there is a login).</param>
    public static SmtpClient BuildClient(string? host, int port, bool startTls, string? user, Func<string> password)
    {
        ArgumentNullException.ThrowIfNull(password);

        var client = new SmtpClient(host, port)
        {
            EnableSsl = startTls,
            Timeout = (int)Timeout.TotalMilliseconds,
            UseDefaultCredentials = false,
        };

        if (!string.IsNullOrWhiteSpace(user))
        {
            client.Credentials = new NetworkCredential(user, password());
        }

        return client;
    }

    private Effective Current()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            if (_cached is not null && now < _expires)
            {
                return _cached;
            }

            var fromDb = TryReadDatabase(out var failed);
            var value = fromDb ?? FromConfiguration();

            if (!failed)
            {
                _cached = value;
                _expires = now + CacheTtl;
            }

            return value;
        }
    }

    /// <summary>Settings from the DB; <c>null</c> — none, disabled, incomplete, or the DB is unavailable.</summary>
    private Effective? TryReadDatabase(out bool failed)
    {
        failed = false;

        if (scopes is null)
        {
            return null;
        }

        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            DatabaseReads++;

            var row = db.SmtpSettings.AsNoTracking().FirstOrDefault(s => s.Id == SmtpSettings.SingletonId);

            return row is { IsComplete: true }
                ? new Effective(
                    row.Host, row.Port, row.EncryptionMode == SmtpEncryptionMode.StartTls, row.FromAddress,
                    row.FromName, row.AuthMode == SmtpAuthMode.Password ? row.UserName : null, null,
                    row.PasswordProtected, "database")
                : null;
        }
#pragma warning disable CA1031 // An unavailable DB must not break "is it configured": we fall back to the process configuration.
        catch (Exception)
#pragma warning restore CA1031
        {
            failed = true;

            return null;
        }
    }

    private Effective FromConfiguration()
    {
        var port = int.TryParse(Value("Port"), CultureInfo.InvariantCulture, out var p) && p > 0 ? p : DefaultPort;

        return new Effective(
            Value("Host"), port, bool.TryParse(Value("UseStartTls"), out var tls) ? tls : true, Value("From"), null,
            Value("User"), Value("SecretName"), null, "configuration");
    }

    private string? Value(string key)
    {
        var raw = configuration[$"Smtp:{key}"];

        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    /// <summary>A snapshot of the settings the send uses.</summary>
    private sealed record Effective(
        string? Host, int Port, bool StartTls, string? From, string? FromName, string? User, string? SecretName,
        byte[]? PasswordProtected, string Source)
    {
        public bool IsConfigured => Host is not null && From is not null;

        public string PasswordOf(SmtpNotificationSender owner)
        {
            if (PasswordProtected is { Length: > 0 } blob)
            {
                // ⚠ Without a decryptor the blob cannot be read: this is an assembly error, not "login without a password".
                return owner._protector?.Unprotect(blob)
                       ?? throw new InvalidOperationException("The SMTP password is stored but there is no decryptor.");
            }

            // ⚠ A secret name, not a password. An empty secret is a configuration
            // error, not "login without a password": the second variant would silently
            // turn an authenticated send into an anonymous one.
            var secretName = SecretName
                             ?? throw new InvalidOperationException(
                                 "ECR_Smtp__User is set but ECR_Smtp__SecretName is not.");

            return owner._secrets.Find(secretName)
                   ?? throw new InvalidOperationException($"Secret '{secretName}' not found.");
        }
    }
}
