using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Ecr.Api.Health;
using Ecr.Api.Startup;
using Ecr.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace Ecr.Api.Auth;

/// <summary>
/// Two authentication providers, **one** application cookie (FR-6.1).
/// </summary>
/// <remarks>
/// ⚠ A deployment trap that costs a day on the first deploy (ТЗ §13.5 item 7).
/// Negotiate is applied **only** to <c>/api/v1/login/windows</c> via
/// an attribute — all other routes must remain anonymously reachable for
/// authentication, otherwise local users will not even reach the sign-in
/// form (the browser would ask for domain credentials on any request).
///
/// ⛔ Q-222 (audit): this comment used to describe the IIS-fronting model
/// (anonymous access enabled, Windows Authentication at the site level
/// disabled) — outdated. The application is self-hosted on Kestrel as a
/// Windows service, without IIS/nginx (`docs/build/10-installer.md` §11.2);
/// the same principle of restricting Negotiate to a single route remains, there is simply
/// no separate IIS level where it would also have to be disabled manually.
/// </remarks>
public static partial class AuthenticationSetup
{
    /// <summary>Claim with the <c>SecurityStamp</c>: checked on every request.</summary>
    public const string SecurityStampClaim = "ecr:stamp";

    /// <summary>Claim with the user identifier in our database.</summary>
    public const string UserIdClaim = "ecr:uid";

    /// <summary>Claim "password issued one-time" (FR-6.18).</summary>
    /// <remarks>
    /// ⚠ In the cookie, not a database query on every request. The flag is cleared
    /// only by a password change, and that rotates the <c>SecurityStamp</c> — so the old
    /// cookie with the flag stops being valid the same instant.
    /// </remarks>
    public const string MustChangePasswordClaim = "ecr:mustchg";

    /// <summary>Claim with an open "through the user's eyes" simulation session (FR-6.16a, V-06).</summary>
    /// <remarks>
    /// ⚠ In the cookie, not an "is there an open session" query on EVERY request: the session
    /// is rare, and only the requests that carry it should pay for it.
    /// Set at the start of a session, cleared when it ends; sign-out closes the session.
    /// </remarks>
    public const string SimulationSessionClaim = "ecr:sim";

    /// <summary>Claim with the moment of SIGN-IN (Unix seconds, UTC) — for the absolute session limit (S21).</summary>
    /// <remarks>
    /// ⚠ Not <c>AuthenticationProperties.IssuedUtc</c>: with a sliding lifetime it
    /// is renewed on every cookie renewal and no longer remembers the sign-in.
    /// The claim is set once at sign-in (<c>OnSigningIn</c>) and carried over
    /// by cookie reissues (stamp, simulation), since those copy all claims.
    /// </remarks>
    public const string AuthTimeClaim = "ecr:authtime";

    /// <summary>Claim with the sign-in SESSION identifier (PT2-1): it revokes a single session, not all of the user's sessions.</summary>
    /// <remarks>
    /// ⚠ Set once at sign-in and carried over by cookie reissues — like <see cref="AuthTimeClaim"/>. A cookie
    /// issued before the claim appeared does not have it: it lives until its absolute limit (12 h) and is not revoked individually.
    /// </remarks>
    public const string SessionIdClaim = "ecr:sid";

    /// <summary>
    /// Absolute session limit from sign-in, regardless of activity (S21).
    /// </summary>
    /// <remarks>
    /// ⛔ The sliding lifetime (<c>Auth:SlidingHours</c>) by itself extends
    /// the session indefinitely as long as it is used: a stolen cookie that is
    /// "kept alive" with requests never died. Twelve hours is a working
    /// shift with a margin: a person signs in once a day, and a session longer than a day is
    /// no longer "the same person at the same desk". A constant rather than
    /// configuration, deliberately: a security limit must not be quietly turned off by a key.
    /// </remarks>
    public static readonly TimeSpan AbsoluteSessionLifetime = TimeSpan.FromHours(12);

    /// <summary>
    /// Thumbprint of the certificate used to encrypt the key ring keys (`MI-01`, `D14-08`).
    /// </summary>
    /// <remarks>
    /// ⚠ A separate key, not `Kestrel:Endpoints:Https`, and this is a judgment call, not
    /// an oversight: the "Transport" step in the wizard does not exist yet (`W0.1`), and binding
    /// to something that does not exist would mean writing a read of a nonexistent configuration
    /// shape and calling it support. When `W0.1` introduces transport,
    /// this line will get its value from the same thumbprint — a one-line
    /// replacement, not a rework.
    /// </remarks>
    public const string CertificateThumbprintKey = "Auth:DataProtection:CertificateThumbprint";

    /// <summary>Configures the authentication schemes.</summary>
    public static IServiceCollection AddEcrAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<string, X509Certificate2?>? certificateLookup = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        AddEcrDataProtection(services, configuration, certificateLookup ?? FindInLocalMachine);

        // Default = the value from appsettings.json: the product has always shipped `ecr.auth`,
        // changing the name would sign everyone out on upgrade.
        var cookieName = configuration["Auth:CookieName"] ?? "ecr.auth";
        var requireHttps = configuration.GetValue("Auth:RequireHttps", defaultValue: true);
        var slidingHours = configuration.GetValue("Auth:SlidingHours", defaultValue: 8);

        var builder = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = cookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = requireHttps
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromHours(slidingHours);
                options.SlidingExpiration = true;

                // ⚠ This is an API, not MVC: a redirect to the sign-in page would turn
                // 401 into 302 with HTML, and the client would see "success" instead of a denial.
                options.Events.OnRedirectToLogin = context =>
                {
                    // D-471: the session was just rejected due to inactivity — respond with the reason, not an empty 401.
                    IdleSession.ThrowIfExpired(context.HttpContext);
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };

                // S21: the sign-in moment goes into the cookie, the absolute limit is checked on every request.
                options.Events.OnSigningIn = StampAuthTime;
                options.Events.OnValidatePrincipal = RejectIfPastAbsoluteLifetimeAsync;
            });

        // ⚠ Negotiate is registered CONDITIONALLY, and this is not a convenience for tests.
        // NegotiateHandler implements IAuthenticationRequestHandler, i.e. its
        // HandleRequestAsync runs on EVERY request, not only on
        // /api/v1/login/windows. It requires IConnectionItemsFeature, which
        // neither TestServer nor a reverse proxy without Kestrel/HTTP.sys has, and
        // then any request gets a 500, including /health/live (`Q-054`).
        //
        // Enabled by default: in production behind IIS it is needed.
        if (configuration.GetValue("Auth:EnableNegotiate", defaultValue: true))
        {
            // ⛔ PT-4 (pentest 2026-11; human decision 16.11: NTLM is FORBIDDEN by default, configurable):
            // Negotiate silently falls back to NTLM, and NTLM is not bound to the target — someone else's sign-in attempt can be
            // relayed here to obtain the victim's session. Kestrel does not check binding to the TLS channel. Therefore
            // only Kerberos is accepted until the site explicitly allows NTLM.
            var allowNtlm = configuration.GetValue(AllowNtlmKey, defaultValue: false);
            builder.AddNegotiate(options =>
            {
                options.Events = new NegotiateEvents
                {
                    OnAuthenticated = context =>
                    {
                        if (!allowNtlm && !IsKerberos(context.Principal))
                        {
                            context.Fail("NTLM is not accepted (" + AllowNtlmKey + " = false).");
                        }

                        return Task.CompletedTask;
                    },
                };
            });
        }

        // ✎ integ-ad-email (16.12): email from AD during Windows sign-in; switch — Auth:Windows:SyncEmailFromDirectory.
        services.AddMemoryCache();
        services.AddSingleton<Ecr.Application.Ports.IDirectoryEmailLookup, ActiveDirectoryEmailLookup>();

        services.AddAuthorization();
        return services;
    }

    /// <summary>Whether to accept NTLM at Windows sign-in. By default — no (PT-4): NTLM is relayable.</summary>
    public const string AllowNtlmKey = "Auth:Negotiate:AllowNtlm";

    /// <summary>Whether authentication went through Kerberos (and not a fallback to NTLM).</summary>
    /// <param name="principal">The principal produced by the Negotiate handler.</param>
    /// <remarks>Anything that is not Kerberos (NTLM, bare "Negotiate", empty) is a denial.</remarks>
    public static bool IsKerberos(ClaimsPrincipal? principal)
    {
        // ⚠ Without the OperatingSystem.IsWindows() check the CA1416 analyzer stops the build:
        // WindowsIdentity.AuthenticationType exists only on Windows.
        var package = OperatingSystem.IsWindows() && principal?.Identity is System.Security.Principal.WindowsIdentity windows
            ? windows.AuthenticationType
            : principal?.Identity?.AuthenticationType;

        return string.Equals(package, "Kerberos", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sets the sign-in moment if it is not there yet (first sign-in, not a reissue).</summary>
    /// <param name="context">Cookie signing context.</param>
    private static Task StampAuthTime(CookieSigningInContext context)
    {
        if (context.Principal?.Identity is ClaimsIdentity identity)
        {
            var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
            if (!identity.HasClaim(c => c.Type == AuthTimeClaim))
            {
                identity.AddClaim(new Claim(
                    AuthTimeClaim, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
            }

            if (!identity.HasClaim(c => c.Type == SessionIdClaim))
            {
                identity.AddClaim(new Claim(SessionIdClaim, Guid.NewGuid().ToString("N")));
            }

            // D-471: sign-in is also a human action; the inactivity countdown starts from it.
            IdleSession.StampOnSignIn(identity, now);
        }

        return Task.CompletedTask;
    }

    /// <summary>Rejects a cookie whose sign-in is older than <see cref="AbsoluteSessionLifetime"/>.</summary>
    /// <param name="context">Cookie validation context.</param>
    /// <remarks>
    /// ⚠ A cookie without a sign-in moment is also rejected: otherwise a cookie issued before
    /// the limit appeared would live on its sliding lifetime indefinitely. The cost is one-time —
    /// after deployment everyone signs in again.
    /// </remarks>
    private static async Task RejectIfPastAbsoluteLifetimeAsync(CookieValidatePrincipalContext context)
    {
        var raw = context.Principal?.FindFirst(AuthTimeClaim)?.Value;
        var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();

        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && now - DateTimeOffset.FromUnixTimeSeconds(seconds) < AbsoluteSessionLifetime)
        {
            // PT2-1: the session was revoked by an inactivity sign-out — the cookie and its copies are dead, other sessions live.
            if (await IdleSession.IsRevokedAsync(context).ConfigureAwait(false))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                             .ConfigureAwait(false);
                return;
            }

            // D-471: within the 12 h — there is also an inactivity limit (its denial itself clears the cookie and writes the log).
            await IdleSession.ValidateAsync(context, now).ConfigureAwait(false);
            return;
        }

        // The principal is cleared — the request goes on anonymously and gets 401 on [Authorize]
        // (`OnRedirectToLogin`); the dead cookie is erased by the same response.
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                     .ConfigureAwait(false);
    }

    /// <summary>
    /// Shared DataProtection key ring in the database (`MI-01`, `D-32`).
    /// </summary>
    /// <remarks>
    /// ⛔ Three calls, and each closes its own failure, rather than "configuring
    /// the library":
    /// <list type="bullet">
    /// <item><c>SetApplicationName</c> — without it the application name is taken from
    /// <c>IHostEnvironment.ApplicationName</c> and becomes part of the key purpose
    /// chain. Two instances with different process names (the service and the same code under a
    /// console) have a DIFFERENT chain — a shared key table will not
    /// save them.</item>
    /// <item><c>PersistKeysToDbContext</c> — without it the keys live in the
    /// account profile; under a service account without a loaded profile
    /// they are ephemeral, and a service restart signs everyone out even on ONE
    /// instance.</item>
    /// <item><c>ProtectKeysWithCertificate</c> — only when a thumbprint is set.
    /// Otherwise the keys sit in the table in the clear, and that is exactly what
    /// <c>/health/db</c> shows: a silent unprotected mode is what the directive
    /// explicitly does not want.</item>
    /// </list>
    ///
    /// ⛔ S11 (security audit): in Production an unprotected ring is a startup refusal
    /// (<see cref="UnprotectedInProductionMessage"/>), because a clear key in the
    /// table or backup allows forging the <c>ecr.auth</c> cookie with anyone's <c>ecr:uid</c>.
    /// Protection is certificate only: <c>ProtectKeysWithDpapi</c> (machine
    /// key) on two nodes behind a balancer (D-32) would give each node
    /// keys the other cannot decrypt. Development and tests — as before.
    ///
    /// ⚠ A thumbprint is set but the certificate is missing — this is a startup refusal, not a
    /// fallback to the unprotected mode. A silent fallback would produce a system that
    /// believes itself protected, and the administrator would learn about it not from health but
    /// from an audit.
    /// </remarks>
    private static void AddEcrDataProtection(
        IServiceCollection services, IConfiguration configuration, Func<string, X509Certificate2?> lookup)
    {
        var builder = services.AddDataProtection()
            .SetApplicationName("Ecr")
            .PersistKeysToDbContext<EcrDbContext>();

        // ⛔ S11: in Production an unprotected ring is a startup refusal, not a line in
        // health. The FACT is checked (the `XmlEncryptor` of the assembled options), not
        // the presence of a configuration key — by the same principle as
        // `DataProtectionKeyProtection`: "what the application did".
        var allowUnprotected = configuration.GetValue(AllowUnprotectedKeysKey, defaultValue: false);
        services.AddOptions<KeyManagementOptions>()
            .Validate<IHostEnvironment, ILoggerFactory>(
                (options, environment, loggers) => CheckKeyProtection(environment, options, allowUnprotected, loggers),
                UnprotectedInProductionMessage)
            .ValidateOnStart();

        var thumbprint = configuration[CertificateThumbprintKey];
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            services.AddSingleton(DataProtectionKeyProtection.Unprotected);
            return;
        }

        var current = FindCertificate(thumbprint, lookup);
        builder.ProtectKeysWithCertificate(current);

        // D-267: after a certificate replacement the old ring keys remain encrypted
        // with the OLD certificate. Without `UnprotectKeysWithAnyCertificate` they are unreadable
        // irrevocably (sessions, channel secrets), and the failure is silent. A not-found previous
        // thumbprint is a Warning, not a startup refusal: the current certificate is already required.
        var readable = new List<string> { HttpsTransport.Normalize(thumbprint) };
        var missingPrevious = new List<string>();
        var previousCertificates = new List<X509Certificate2>();
        foreach (var previous in ParsePreviousThumbprints(configuration))
        {
            var certificate = lookup(previous);
            if (certificate is null)
            {
                missingPrevious.Add(previous);
                continue;
            }

            previousCertificates.Add(certificate);
            readable.Add(previous);
        }

        if (previousCertificates.Count > 0)
        {
            builder.UnprotectKeysWithAnyCertificate([.. previousCertificates]);
        }

        if (missingPrevious.Count > 0)
        {
            services.AddOptions<KeyManagementOptions>()
                .Validate<ILoggerFactory>(
                    (_, loggers) =>
                    {
                        LogMissingPrevious(
                            loggers.CreateLogger("Ecr.Startup"), PreviousCertificateThumbprintsKey,
                            string.Join(", ", missingPrevious));
                        return true;
                    });
        }

        services.AddSingleton(DataProtectionKeyProtection.ProtectedBy(thumbprint, readable));
    }

    /// <summary>
    /// Thumbprints of certificates that previously encrypted the Data Protection key ring
    /// (array or list via <c>;</c>/<c>,</c>). Empty — behavior unchanged (D-267).
    /// </summary>
    public const string PreviousCertificateThumbprintsKey = "Auth:DataProtection:PreviousCertificateThumbprints";

    /// <summary>Normalized thumbprints of previous certificates from configuration.</summary>
    public static IReadOnlyList<string> ParsePreviousThumbprints(IConfiguration configuration)
    {
        var section = configuration.GetSection(PreviousCertificateThumbprintsKey);
        var raw = new List<string>();
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            raw.AddRange(section.Value.Split(';', ','));
        }

        raw.AddRange(section.GetChildren().Select(c => c.Value ?? string.Empty));

        return raw.Select(HttpsTransport.Normalize)
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Key}: certificate(s) {Thumbprints} not found in the certificate store - key-ring keys encrypted with them will stay unreadable.")]
    private static partial void LogMissingPrevious(ILogger logger, string key, string thumbprints);

    /// <summary>Looks up a certificate by thumbprint in <c>LocalMachine\My</c>; <c>null</c> — not found.</summary>
    internal static X509Certificate2? FindInLocalMachine(string thumbprint)
    {
        var normalized = new string(thumbprint.Where(char.IsLetterOrDigit).ToArray());
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false);
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>
    /// Explicit consent to an unprotected ring in Production — only for one-off
    /// stands (`tools/smoke.ps1`, `tools/e2e-stand.ps1`, `tools/setup-dev-db.ps1`).
    /// </summary>
    /// <remarks>
    /// ⚠ Not a quiet loophole for a site: with this key in Production startup
    /// writes Critical with the reason, and the <c>db</c> check is <c>Degraded</c> with
    /// the same reason. <c>deploy-ecr.ps1</c> never sets this key —
    /// this is held by the guard <c>DeployScriptNeverAllowsUnprotectedKeysTests</c>.
    /// </remarks>
    public const string AllowUnprotectedKeysKey = "Auth:DataProtection:AllowUnprotectedKeys";

    /// <summary>Startup refusal text in Production without key protection (S11).</summary>
    public const string UnprotectedInProductionMessage =
        "Production: ключі кільця DataProtection у sec.DataProtectionKey не захищені — служба не стартує. "
        + "Хто читає базу або її бекап, той підробляє cookie сеансу будь-якого користувача. "
        + "Задай " + CertificateThumbprintKey + " (змінна ECR_Auth__DataProtection__CertificateThumbprint) — "
        + "відбиток сертифіката з закритим ключем у LocalMachine\\My, ОДНОГО для всіх вузлів "
        + "(DPAPI машини не підходить: вузлів за балансувальником два й більше, D-32). "
        + "Лише для одноразового стенда: " + AllowUnprotectedKeysKey + " = true (тоді старт пише Critical, "
        + "а /health/db — Degraded).";

    /// <summary>Critical text at startup when Production runs unprotected by explicit consent (S11).</summary>
    public const string UnprotectedByConsentMessage =
        "Production: ключі кільця DataProtection у sec.DataProtectionKey НЕ захищені — старт дозволено лише "
        + "явною згодою " + AllowUnprotectedKeysKey + " = true (одноразовий стенд). Хто читає базу або її бекап, "
        + "той підробляє cookie сеансу будь-якого користувача. На майданчику: прибери згоду й задай "
        + CertificateThumbprintKey + ".";

    /// <summary>
    /// Check of the key protection requirement at startup (S11): <c>false</c> — startup
    /// refusal; consent in Production — Critical in the log and startup proceeds.
    /// </summary>
    /// <param name="environment">Host environment.</param>
    /// <param name="options">Assembled key management options.</param>
    /// <param name="allowUnprotected">Value of <see cref="AllowUnprotectedKeysKey"/>.</param>
    /// <param name="loggers">Logger factory.</param>
    internal static bool CheckKeyProtection(
        IHostEnvironment environment, KeyManagementOptions options, bool allowUnprotected, ILoggerFactory loggers)
    {
        if (!environment.IsProduction() || options.XmlEncryptor is not null)
        {
            return true;
        }

        if (!allowUnprotected)
        {
            return false;
        }

        var logger = loggers.CreateLogger("Ecr.Startup");
        LogUnprotectedByConsent(logger, UnprotectedByConsentMessage);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "{Message}")]
    private static partial void LogUnprotectedByConsent(ILogger logger, string message);

    /// <summary>Certificate by thumbprint in <c>LocalMachine\My</c> (`D14-08`).</summary>
    private static X509Certificate2 FindCertificate(string thumbprint, Func<string, X509Certificate2?> lookup)
    {
        // Spaces and non-breaking spaces: the thumbprint is usually copied from the Windows
        // certificate window, where it is printed in groups of two characters.
        var normalized = new string(thumbprint.Where(char.IsLetterOrDigit).ToArray());

        X509Certificate2? found;

        // ⛔ An unreachable store has the same consequence as a missing certificate:
        // the configured protection CANNOT be applied. So the refusal is the same, and
        // not a raw `CryptographicException` from the startup pipeline.
        //
        // ⚠ Found by the gate, not by reasoning: on the Linux CI runner
        // `LocalMachine\My` cannot be opened at all, and the test "thumbprint set but
        // missing fails startup" failed — not because the product did not
        // fail startup, but because it failed it with a DIFFERENT exception. Locally on
        // Windows this is not visible.
        try
        {
            found = lookup(normalized);
        }
        catch (Exception unreachable) when (unreachable is System.Security.Cryptography.CryptographicException
                                                         or PlatformNotSupportedException
                                                         or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"{CertificateThumbprintKey} = '{thumbprint}': the LocalMachine\\My store is unavailable "
                + $"({unreachable.GetType().Name}: {unreachable.Message}). Either make it accessible to "
                + "the service account, or (outside Production only) remove the key - then the key-ring keys "
                + "will lie unprotected in sec.DataProtectionKey, and /health/db will report it.",
                unreachable);
        }

        if (found is null)
        {
            throw new InvalidOperationException(
                $"{CertificateThumbprintKey} = '{thumbprint}': no certificate with this thumbprint in "
                + "LocalMachine\\My. Either install the certificate, or (outside Production only) remove the key - then "
                + "the key-ring keys will lie unprotected in sec.DataProtectionKey, and /health/db will report it.");
        }

        return found;
    }
}
