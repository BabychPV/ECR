using System.Globalization;
using System.Security.Claims;
using Ecr.Api.Errors;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Ecr.Api.Auth;

/// <summary>
/// Checks the <c>SecurityStamp</c> on every request.
/// </summary>
/// <remarks>
/// The point is precisely immediacy: a revoked role must stop taking effect **before**
/// the session ends, not after the cookie expires (security test no. 2).
/// </remarks>
public sealed class SecurityStampMiddleware(RequestDelegate next)
{
    /// <summary>Handles the request.</summary>
    public async Task InvokeAsync(HttpContext context, Ecr.Infrastructure.Security.SecurityStampValidator validator)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(validator);

        // Anonymous requests pass without a check: there is nothing to check, and
        // an extra database query on every /health call would cost more.
        // ⛔ A1-09: the SPA shell does not check the stamp. Otherwise F5 after a permission change
        // gave a raw JSON 401 instead of the application, and a sign-out on page load
        // swallowed the reason: the client gets it from `/api/v1/me`.
        if (context.User is not { Identity.IsAuthenticated: true } || Ecr.Api.Middleware.SpaShell.IsShellNavigation(context))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var userIdClaim = context.User.FindFirstValue(AuthenticationSetup.UserIdClaim);
        var stamp = context.User.FindFirstValue(AuthenticationSetup.SecurityStampClaim);

        if (!int.TryParse(userIdClaim, CultureInfo.InvariantCulture, out var userId)
            || string.IsNullOrEmpty(stamp)
            || !await validator.IsCurrentAsync(userId, stamp, context.RequestAborted).ConfigureAwait(false))
        {
            // The cookie is signed by us and formally valid, but behind it stands
            // a revoked state. Sign-out is mandatory: otherwise the client would carry
            // a dead cookie until expiry and get 401 on everything.
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);

            throw new Application.Errors.AccessDeniedException(
                ErrorCodes.Unauthorized,
                "Сесія втратила чинність: права користувача змінилися.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.securityStampStale" });
        }

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            var selfRotation = context.RequestServices.GetRequiredService<Ecr.Infrastructure.Security.SelfStampRotation>();
            selfRotation.BindRequestUser(userId);
            context.Response.OnStarting(() => ReissueIfStampRotatedAsync(context, validator, selfRotation, userId, stamp));
        }

        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// The action could have rotated the executor's own stamp (grants of their own role,
    /// assigning roles to themselves): then we issue them a new cookie with the new stamp
    /// in the same response, rather than a 401 on the next request. Permissions are not
    /// stored in the cookie — the profile is built from the new stamp, so narrowed permissions take effect at once.
    /// </summary>
    /// <remarks>
    /// ⛔ L1-01: ONLY the stamp written by this very request is reissued
    /// (<see cref="Ecr.Infrastructure.Security.SelfStampRotation"/>), and only while
    /// it is the one in the DB. Someone else's rotation (lock, password reset, "sign out
    /// everywhere" from another device) is a revocation, and reissuing the cookie for it
    /// would hand the revoked session a fresh 12 hours.
    /// </remarks>
    private static async Task ReissueIfStampRotatedAsync(
        HttpContext context,
        Ecr.Infrastructure.Security.SecurityStampValidator validator,
        Ecr.Infrastructure.Security.SelfStampRotation selfRotation,
        int userId,
        string stamp)
    {
        if (context.Response.StatusCode >= 400 || AuthCookieAlreadyWritten(context))
        {
            return; // the endpoint signed out by itself (password change) or issued the cookie itself
        }

        if (selfRotation.NewStamp is not { } expected)
        {
            return; // this request did not rotate the stamp — nothing to reissue
        }

        // ⛔ AN-26b: the rotation was not started from this cookie's stamp — it has already been revoked
        // (password reset, "sign out everywhere"), and the request slipped through the check from the cache.
        if (!string.Equals(selfRotation.PreviousStamp, stamp, StringComparison.Ordinal))
        {
            return;
        }

        var current = await validator.ReadCurrentAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (!string.Equals(current, expected, StringComparison.Ordinal))
        {
            return; // the transaction was rolled back or someone else already rotated the stamp
        }

        var claims = context.User.Claims
            .Where(c => c.Type != AuthenticationSetup.SecurityStampClaim)
            .Select(c => new Claim(c.Type, c.Value))
            .Append(new Claim(AuthenticationSetup.SecurityStampClaim, expected));
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity))
                     .ConfigureAwait(false);
    }

    private static bool AuthCookieAlreadyWritten(HttpContext context)
    {
        var name = context.RequestServices
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).Cookie.Name;

        return !string.IsNullOrEmpty(name)
            && context.Response.Headers.SetCookie.Any(v => v?.StartsWith(name, StringComparison.Ordinal) == true);
    }
}
