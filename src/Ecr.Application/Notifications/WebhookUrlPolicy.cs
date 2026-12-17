// src/Ecr.Application/Notifications/WebhookUrlPolicy.cs
namespace Ecr.Application.Notifications;

/// <summary>
/// Захист від SSRF: куди серверу дозволено слати вебхук (<c>BE-33</c>).
/// </summary>
/// <remarks>
/// ⛔ Перелік — із конфігурації ПРОЦЕСУ
/// (<c>Notifications:WebhookAllowedHostSuffixes</c>), не з інтерфейсу: інакше
/// той, хто має право керувати каналами, сам собі дозволив би будь-який хост.
/// Порожній перелік — жоден вебхук не приймається.
///
/// Запис переліку (аудит безпеки 17.12, C-4):
/// • <c>.domain</c> або <c>*.domain</c> — СУФІКС: будь-який хост під <c>domain</c> (сам <c>domain</c> — ні);
/// • <c>host.domain</c> без крапки попереду — ТОЧНИЙ хост і більше нічого.
/// ⚠ Широкі суфікси спільних хмарних доменів (<c>.logic.azure.com</c>,
/// <c>.powerplatform.com</c>) пускають кінцеві точки БУДЬ-ЯКОГО тенанта Azure —
/// дефолт їх не містить; хост Logic Apps тенанта замовника адміністратор дописує
/// точним записом.
/// </remarks>
public sealed class WebhookUrlPolicy(IEnumerable<string> allowedHosts)
{
    private readonly (string[] Exact, string[] Suffixes) _rules = Parse(allowedHosts);

    /// <summary>Чи можна зберегти цей URL як адресу вебхука.</summary>
    public bool IsAllowed(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.HostNameType != UriHostNameType.Dns
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();

        return Array.Exists(_rules.Exact, exact => string.Equals(host, exact, StringComparison.Ordinal))
            || Array.Exists(_rules.Suffixes, suffix => host.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static (string[] Exact, string[] Suffixes) Parse(IEnumerable<string>? entries)
    {
        var exact = new List<string>();
        var suffixes = new List<string>();

        foreach (var raw in entries ?? [])
        {
            var entry = (raw ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();

            // ⚠ Суфікс завжди з крапкою попереду: «webhook.office.com» як суфікс
            // пустив би `evilwebhook.office.com`.
            if (entry.StartsWith("*.", StringComparison.Ordinal) || entry.StartsWith('.'))
            {
                var domain = entry.TrimStart('*').TrimStart('.');
                if (domain.Length > 0)
                {
                    suffixes.Add("." + domain);
                }
            }
            else if (entry.Length > 0)
            {
                exact.Add(entry);
            }
        }

        return ([.. exact], [.. suffixes]);
    }
}
