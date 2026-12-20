// src/Ecr.Infrastructure/Notifications/TeamsWebhookSender.cs
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Microsoft.AspNetCore.DataProtection;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// Delivery to Teams via a Workflows (Power Automate) webhook — as an Adaptive Card body
/// (<c>BE-34</c>).
/// </summary>
/// <remarks>
/// ⛔ The classic "Office 365 connectors" and their <c>MessageCard</c> are being retired by Microsoft,
/// so the format here is an Adaptive Card in a <c>message</c> envelope,
/// and the sender relies on nothing else.
///
/// ⛔ There are NO retries inside and there will be none: the retry is the next run of
/// <c>NotificationJob</c>. A retry loop of its own here would mean that a single
/// unavailable address holds dispatching to ALL channels for tens of seconds, while
/// the delivery log stays silent until the attempts end.
///
/// ⚠ The webhook address is the channel's SECRET ITSELF (whoever knows it writes to the channel,
/// `BE-33`), so it goes neither into the failure text nor into the log.
/// </remarks>
public sealed class TeamsWebhookSender(
    IHttpClientFactory clients, IDataProtectionProvider protection, WebhookUrlPolicy webhooks)
    : INotificationChannelSender
{
    /// <summary>The client name in <see cref="IHttpClientFactory"/>.</summary>
    /// <remarks>
    /// ⚠ A named client, not a custom <c>new HttpClient</c>: one created
    /// by hand keeps the connection after a DNS change, and dispatching goes to an address that
    /// no longer exists.
    /// </remarks>
    public const string HttpClientName = "Ecr.Notifications.Teams";

    /// <summary>The primary handler of the webhook client: WITHOUT automatic redirects.</summary>
    /// <remarks>
    /// ⛔ The host allow list is checked only for the address from the secret; a 302 to a foreign host (or an internal address)
    /// would bypass it, so a 3xx response is an ordinary failure ("responded 302"), not a transition.
    /// </remarks>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    /// <summary>The card schema version understood by Workflows.</summary>
    public const string CardVersion = "1.5";

    /// <summary>
    /// How long to wait for the webhook before considering the attempt failed.
    /// </summary>
    /// <remarks>
    /// Ten seconds: this is HTTP to a cloud endpoint, not an SMTP session (there it is 30 s).
    /// Longer would mean that one silent channel eats the budget of a run in
    /// which others are waiting their turn.
    /// </remarks>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The same purpose the secret was protected with on save (<c>BE-33</c>).</summary>
    private readonly IDataProtector _protector =
        protection.CreateProtector(DataProtectionNotificationSecretProtector.Purpose);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public NotificationChannelKind Kind => NotificationChannelKind.TeamsWebhook;

    /// <inheritdoc />
    public async Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);

        var url = AddressOf(channel);

        // ⛔ The allowed host list is checked ONE MORE time, before sending:
        // the check on save (`BE-33`) concerned the process configuration that
        // was in effect THEN. Without this line a narrowing of the list would not apply
        // to already saved channels — that is, exactly where it is needed.
        if (!webhooks.IsAllowed(url))
        {
            throw new InvalidOperationException(
                $"Channel '{channel.Name}': the webhook address is not in the allowed hosts "
                + "(Notifications:WebhookAllowedHostSuffixes).");
        }

        var client = clients.CreateClient(HttpClientName);

        // ⚠ The bound belongs to the SENDER, not to the container registration: otherwise
        // a forgotten lambda in `AddHttpClient` would silently return the default 100 seconds.
        client.Timeout = Timeout;

        using var content = new StringContent(Card(channel, message), Encoding.UTF8, "application/json");
        using var response = await PostAsync(client, url, content, channel, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // ⛔ Neither the address nor the response body: the first is a secret, the second the webhook
            // may return with an echo of the request. The code and the channel name go to the log.
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"Канал «{channel.Name}»: вебхук відповів {(int)response.StatusCode}."));
        }
    }

    /// <summary>
    /// The call itself — with a timeout converted into an ORDINARY failure.
    /// </summary>
    /// <param name="client">A client with the bound already set.</param>
    /// <param name="url">The webhook address.</param>
    /// <param name="content">The request body.</param>
    /// <param name="channel">The channel — only for the name in the failure.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ The thinnest spot of the sender. An exhausted <see cref="HttpClient.Timeout"/>
    /// throws <see cref="TaskCanceledException"/>, i.e.
    /// <see cref="OperationCanceledException"/> — the same thing that an application stop
    /// signals, which the dispatcher DELIBERATELY lets up. Without this
    /// conversion a silent webhook would abort the whole dispatch run, not
    /// leaving a <c>Failed</c> row for itself nor for the channels after it. The two can
    /// be told apart only by <paramref name="ct"/>.
    /// </remarks>
    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string url, HttpContent content, NotificationChannel channel, CancellationToken ct)
    {
        try
        {
            return await client.PostAsync(new Uri(url), content, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Канал «{channel.Name}»: вебхук не відповів за {Timeout.TotalSeconds:0} с."),
                error);
        }
    }

    /// <summary>Decrypts the webhook address from the channel secret.</summary>
    /// <param name="channel">Channel.</param>
    private string AddressOf(NotificationChannel channel)
    {
        if (channel.SecretProtected is not { Length: > 0 })
        {
            throw new InvalidOperationException(
                $"Channel '{channel.Name}': the webhook address is not set (PUT .../channels/{{id}}/secret).");
        }

        try
        {
            return Encoding.UTF8.GetString(_protector.Unprotect(channel.SecretProtected)).Trim();
        }
        catch (System.Security.Cryptography.CryptographicException error)
        {
            // ⚠ The DataProtection key ring is shared and lives in the database (`MI-01`),
            // but restoring the database without it makes the blob unreadable. This is
            // a configuration state, not a defect, and it must be named.
            throw new InvalidOperationException(
                $"Channel '{channel.Name}': the webhook address could not be decrypted - "
                + "the DataProtection key ring changed, set the address again.",
                error);
        }
    }

    /// <summary>The request body: a <c>message</c> envelope with one Adaptive Card.</summary>
    /// <param name="channel">The channel — the card title comes from there.</param>
    /// <param name="message">Subject and text.</param>
    internal static string Card(NotificationChannel channel, NotificationMessage message)
    {
        var title = TitleOf(channel);

        var blocks = new List<Dictionary<string, object?>>();

        if (!string.IsNullOrWhiteSpace(title))
        {
            blocks.Add(Text(title!, "Large", bold: true));
        }

        blocks.Add(Text(message.Subject, "Medium", bold: true));
        blocks.Add(Text(message.Body, size: null, bold: false));

        var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "message",
            ["attachments"] = new[]
            {
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["contentUrl"] = null,
                    ["content"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                        ["type"] = "AdaptiveCard",
                        ["version"] = CardVersion,
                        ["body"] = blocks,
                    },
                },
            },
        };

        return JsonSerializer.Serialize(envelope, Json);
    }

    /// <summary>The card title from the channel's non-secret parameters.</summary>
    /// <param name="channel">Channel.</param>
    /// <remarks>
    /// ⚠ A corrupted <c>SettingsJson</c> must not fail dispatching: the title is
    /// decoration, while the failure message must get through.
    /// </remarks>
    private static string? TitleOf(NotificationChannel channel)
    {
        try
        {
            return JsonSerializer
                .Deserialize<NotificationChannelSettings>(channel.SettingsJson, Json)?.Title;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Breaks the Markdown link syntax <c>[text](address)</c> without changing the visible text.</summary>
    /// <param name="text">The block text.</param>
    /// <remarks>
    /// ⛔ CNT-3 (audit 2026-12). <c>TextBlock</c> renders a subset of Markdown, and <c>[click here](https://…)</c> in the subject
    /// or text (failure details carry user data: names, codes, error texts) became a link with a spoofed
    /// text. A zero-width space U+200B is placed between <c>]</c> and <c>(</c>: a link (and an image <c>![…](…)</c>)
    /// without an adjacent <c>](</c> is not recognized by any renderer — unlike escaping with <c>\[</c>, whose support in the
    /// Teams client we cannot verify. The rest of the markup (<c>**</c>, <c>_</c>, lists) is left alone: it is only
    /// formatting, and escaping <c>_</c> would corrupt bare addresses that the product itself puts into the text.
    /// </remarks>
    internal static string WithoutMarkdownLinks(string text)
        => text.Replace("](", "]\u200B(", StringComparison.Ordinal);

    private static Dictionary<string, object?> Text(string text, string? size, bool bold)
    {
        var block = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "TextBlock",
            ["text"] = WithoutMarkdownLinks(text),
            ["wrap"] = true,
        };

        if (size is not null)
        {
            block["size"] = size;
        }

        if (bold)
        {
            block["weight"] = "Bolder";
        }

        return block;
    }
}
