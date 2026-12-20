using System.Reflection;
using Ecr.Application.PublicApi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Data returned WITHOUT authentication (<c>BE-07</c>).</summary>
/// <remarks>
/// ⛔ A separate controller with its own <c>/api/v1/public</c> prefix, not an action in
/// <see cref="AuthController"/>. The reason is not stylistic: the anonymous surface must
/// be ENUMERABLE. While anonymous actions are scattered across controllers next to
/// protected ones, the only way to learn the full list is to reread all
/// controllers and not make a mistake; with a prefix it is one search. The third anonymous
/// route (after login and the string catalog) is exactly the moment when the cost
/// of scattering becomes visible.
///
/// ⚠ What exactly may be put here — see
/// <see cref="GetPublicBootstrapHandler"/>. In short: a field is allowed only if
/// it does NOT let one distinguish an existing login from a nonexistent one and does NOT name
/// internal deployment details.
/// </remarks>
[ApiController]
[Route("api/v1/public")]
public sealed class PublicController(
    GetPublicBootstrapHandler bootstrap,
    IAuthenticationSchemeProvider schemes) : ControllerBase
{
    /// <summary>Product version, languages and available sign-in methods.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The action accepts NO parameter — no path, no query string, no body.
    /// This is the proof that the response cannot depend on the user name:
    /// it has nowhere to take it from.
    /// </remarks>
    [HttpGet("bootstrap")]
    [AllowAnonymous]
    [ProducesResponseType<PublicBootstrapResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Bootstrap(CancellationToken ct)
    {
        // ⛔ The state of the schemes is taken from the PIPELINE, not by rereading
        // `Auth:EnableNegotiate` from the configuration. The key and the actual registration are
        // two different things: `AddEcrAuthentication` reads the key once at startup,
        // and any future condition around `builder.AddNegotiate()` (missing
        // package, platform, failure) would silently make them diverge. Then the login screen
        // would show a domain sign-in button that is guaranteed to give 401.
        var registered = await schemes.GetAllSchemesAsync().ConfigureAwait(false);
        var names = registered.Select(scheme => scheme.Name).ToHashSet(StringComparer.Ordinal);

        var response = await bootstrap
            .HandleAsync(
                new PublicBootstrapRequest(
                    typeof(PublicController).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                        ?.InformationalVersion,
                    names.Contains(NegotiateDefaults.AuthenticationScheme),
                    names.Contains(CookieAuthenticationDefaults.AuthenticationScheme)),
                ct)
            .ConfigureAwait(false);

        return Ok(response);
    }
}
