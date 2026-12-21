using System.Net;
using System.Net.Http.Headers;

namespace Ecr.Adapters.PiAf;

/// <summary>How PI Web API authenticates ECR requests.</summary>
public enum PiWebApiAuthMode
{
    /// <summary><c>Authorization: Basic …</c> header from the secret value.</summary>
    Basic,

    /// <summary><c>Authorization: Bearer …</c> header (or another named scheme) from the secret value.</summary>
    Bearer,

    /// <summary>
    /// Windows authentication (Kerberos/NTLM) by the service account
    /// of the ECR process; there is no header from a secret, the OS supplies the credentials.
    /// </summary>
    Negotiate,
}

/// <summary>
/// Selection of the PI Web API authentication mode and the HTTP handler for it.
/// </summary>
/// <remarks>
/// ⚠ The mode is a **source setting**, not a code branch (<c>P-12</c>), and
/// lives where the source credentials already live: in the value of the secret whose name
/// is in <c>ext.DataSource.SecretName</c>. There is deliberately no separate column
/// for the mode: it would need a migration, while all the required
/// information is already in the secret.
/// <list type="bullet">
/// <item><c>Basic dXNlcjpwYXNz</c> → <see cref="PiWebApiAuthMode.Basic"/>;</item>
/// <item><c>Bearer eyJ…</c> or a value without a space → <see cref="PiWebApiAuthMode.Bearer"/>
/// (another scheme before the space is passed as is — the behaviour before this change);</item>
/// <item><c>Negotiate</c> (no value), or the secret is missing or empty →
/// <see cref="PiWebApiAuthMode.Negotiate"/>.</item>
/// </list>
/// <para>
/// ⛔ A missing secret used to mean "no header at all" on a plain
/// handler, i.e. an anonymous request — although <c>ISecretProvider</c> and
/// <c>D-34</c> describe it as integrated authentication of the service
/// account. PI Web API with Kerberos answered such a request with
/// <c>401</c>. Now a missing secret really goes under the service
/// account; PI Web API with anonymous access is not broken by this —
/// credentials are sent only in response to a <c>401</c> challenge.
/// </para>
/// </remarks>
public static class PiWebApiAuthentication
{
    /// <summary>Name of the <see cref="IHttpClientFactory"/> client for the <see cref="PiWebApiAuthMode.Negotiate"/> mode.</summary>
    public const string NegotiateClientName = "PiWebApi.Negotiate";

    /// <summary>Secret value that enables Windows authentication explicitly.</summary>
    public const string NegotiateKeyword = "Negotiate";

    /// <summary>Mode from the source's secret value.</summary>
    /// <param name="secret">Secret value; <c>null</c> — not configured.</param>
    public static PiWebApiAuthMode ModeOf(string? secret)
    {
        var value = secret?.Trim();

        if (string.IsNullOrEmpty(value)
            || string.Equals(value, NegotiateKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return PiWebApiAuthMode.Negotiate;
        }

        var separator = value.IndexOf(' ', StringComparison.Ordinal);

        return separator > 0 && string.Equals(value[..separator], "Basic", StringComparison.OrdinalIgnoreCase)
            ? PiWebApiAuthMode.Basic
            : PiWebApiAuthMode.Bearer;
    }

    /// <summary><c>Authorization</c> header for the modes with a secret; for Negotiate — <c>null</c>.</summary>
    /// <param name="secret">Secret value.</param>
    /// <remarks>⛔ The secret value is not logged (FR-6.11).</remarks>
    public static AuthenticationHeaderValue? HeaderOf(string? secret)
    {
        if (ModeOf(secret) == PiWebApiAuthMode.Negotiate)
        {
            return null;
        }

        var value = secret!.Trim();
        var separator = value.IndexOf(' ', StringComparison.Ordinal);

        return separator > 0
            ? new AuthenticationHeaderValue(value[..separator], value[(separator + 1)..])
            : new AuthenticationHeaderValue("Bearer", value);
    }

    /// <summary>Primary HTTP handler for the mode.</summary>
    /// <param name="mode">Authentication mode.</param>
    /// <remarks>
    /// ⚠ For the header modes the process credentials are explicitly disabled: otherwise
    /// a wrong Basic/Bearer could be "rescued" by the service's Kerberos ticket, and
    /// the configuration error would not show up as an error (<c>H-20</c>).
    /// <para>
    /// ⛔ Negotiate: <c>PreAuthenticate = false</c> — credentials go only in
    /// response to a <c>401</c> challenge from this host, not "in advance"; and
    /// <c>AllowAutoRedirect = false</c> — a redirect to ANOTHER host must
    /// not carry the service account's Windows authentication along with it:
    /// a 3xx becomes a collection failure, not a silent Kerberos/NTLM exchange with
    /// a foreign server.
    /// </para>
    /// </remarks>
    public static HttpMessageHandler CreatePrimaryHandler(PiWebApiAuthMode mode)
        => mode == PiWebApiAuthMode.Negotiate
            ? new SocketsHttpHandler
            {
                // Equivalent of HttpClientHandler.UseDefaultCredentials = true.
                Credentials = CredentialCache.DefaultCredentials,
                PreAuthenticate = false,
                AllowAutoRedirect = false,
                ConnectCallback = GuardedSocketConnect.ConnectAsync,
            }
            : new SocketsHttpHandler
            {
                Credentials = null,
                // D-241 item (5): redirects are disabled in ALL modes — a 3xx from an allowed
                // host would otherwise lead to a host outside PiWebApi:AllowedHosts (L3-08).
                AllowAutoRedirect = false,
                ConnectCallback = GuardedSocketConnect.ConnectAsync,
            };
}
