using System.Globalization;
using System.Security.Claims;
using Ecr.Api.Auth;
using Ecr.Application.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Sign-in and sign-out. Two providers, one cookie.</summary>
[ApiController]
[Route("api/v1")]
public sealed class AuthController(
    LoginHandler login,
    GetCurrentUserHandler currentUserHandler,
    Ecr.Application.Common.ICurrentUser currentUser,
    Ecr.Application.Ports.ISimulationService simulation,
    Ecr.Application.Ports.IIdleTimeoutPolicy idleTimeout,
    Ecr.Api.Security.ForwardedClientAddress clientAddress,
    Ecr.Api.Security.LoginFailureThrottle failureThrottle) : ControllerBase
{
    /// <summary>Sign-in of a domain user.</summary>
    /// <remarks>
    /// The **only** endpoint where Negotiate is applied: on the rest IIS has
    /// anonymous access, otherwise local users will not be able to sign in at all.
    /// </remarks>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("login/windows")]
    [Authorize(AuthenticationSchemes = NegotiateDefaults.AuthenticationScheme)]
    public async Task<IActionResult> LoginWindows(CancellationToken ct)
    {
        // The SID is a mapping to the directory, not authorship: the author of an action in the
        // audit is always our UserId (D-37, D-86).
        var sid = User.FindFirstValue(ClaimTypes.PrimarySid)
                  ?? User.FindFirstValue(ClaimTypes.Sid);

        if (string.IsNullOrEmpty(sid))
        {
            return Unauthorized();
        }

        var userName = User.Identity?.Name ?? sid;

        // ⛔ Groups are taken through `ICurrentUser`, not by a second read of
        // `ClaimTypes.GroupSid` here. The rule "membership lies in THIS claim"
        // (FR-6.15a) must have exactly one formulation: two would drift apart silently, and
        // having drifted, would give a sign-in that stays silent about zero matches exactly
        // when the way of reading them changes.
        //
        // ⚠ On this path `HttpContext.User` is the Negotiate principal, i.e. the
        // ticket claims. After `SignInAsync` it is already our cookie, and it holds only
        // the groups that the sign-in carried over itself (`LoginResult.GroupSids`).
        var result = await login
            .HandleWindowsAsync(sid, userName, userName, currentUser.GroupSids, RemoteIp, ct, SocketIp)
            .ConfigureAwait(false);

        await EndSimulationOfPreviousCookieAsync(ct).ConfigureAwait(false);
        await SignInAsync(result).ConfigureAwait(false);
        return Ok(Describe(result));
    }

    /// <summary>Sign-in of a local user.</summary>
    /// <param name="request">Name and password.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("login/local")]
    [AllowAnonymous]
    public async Task<IActionResult> LoginLocal([FromBody] LocalLoginRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ WEB-1: the "name + address" pair limit — BEFORE the handler, i.e. before the record lookup and PBKDF2: identical for a name
        // that does not exist, otherwise the 429 itself would say the name exists. The attempt is reserved now; only success releases it.
        var throttleAddress = clientAddress.KeyOf(HttpContext);
        var throttled = !string.IsNullOrWhiteSpace(request.UserName);
        if (throttled && !failureThrottle.TryReserve(request.UserName, throttleAddress, out var retryAfter))
        {
            await login.RecordThrottledAsync(request.UserName, RemoteIp, ct, SocketIp).ConfigureAwait(false);
            await Ecr.Api.Security.LoginRateLimiting
                .WriteTooManyLoginFailuresAsync(HttpContext, retryAfter, ct).ConfigureAwait(false);
            return new EmptyResult();
        }

        // ⛔ The password exists only as an argument of this call: it reaches neither the log, nor
        // tracing, nor the response (FR-6.11).
        var result = await login
            .HandleAsync(request.UserName, request.Password, RemoteIp, ct, SocketIp)
            .ConfigureAwait(false);

        if (throttled)
        {
            failureThrottle.Reset(request.UserName, throttleAddress);
        }

        await EndSimulationOfPreviousCookieAsync(ct).ConfigureAwait(false);
        await SignInAsync(result).ConfigureAwait(false);
        return Ok(Describe(result));
    }

    /// <summary>Sign-out.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("logout")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        // ⛔ V-06: sign-out also closes the simulation session of this sign-in — otherwise it
        // would stay open in `aud.SimulationSession` forever, and the log
        // would claim that the administrator is still looking through someone else's eyes.
        await EndOwnSimulationAsync(ct).ConfigureAwait(false);

        // ⛔ S21: not only erase the cookie in the browser, but also make it (and its copies)
        // invalid on the server — by rotating the stamp. The consequence and its cost are in
        // `LoginHandler.SignOutAsync`: all of the user's sessions end.
        if (currentUser.UserId is { } userId)
        {
            await login.SignOutAsync(userId, ct).ConfigureAwait(false);
        }

        // D-471: sign-out leaves a trace in the security log with the reason — next to the inactivity sign-out.
        await IdleSession.AuditSignOutAsync(HttpContext, User, new { reason = "user" }).ConfigureAwait(false);

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                         .ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Sign-out due to inactivity: the tab timer reached the limit (D-471).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Unlike <c>POST /api/v1/logout</c>, the stamp is NOT rotated: inactivity of one tab (browser) must not
    /// sign the same person out of another device where they are working (D-471).
    ///
    /// ⛔ PT2-1: "a copy of this cookie is equally dead" was untrue — the action moment lives in the cookie ITSELF, so a copy
    /// could be "kept alive" by requests for up to 12 h. Now exactly this session is revoked (<c>sec.RevokedSession</c>):
    /// the server rejects the cookie and its copies, the user's other sessions live.
    /// </remarks>
    [HttpPost("logout/idle")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> LogoutIdle(CancellationToken ct)
    {
        var minutes = await idleTimeout.GetMinutesAsync(ct).ConfigureAwait(false);

        // ⛔ PT2-1: sign-out due to inactivity is also a sign-out: the simulation session of this sign-in is closed (V-06), otherwise it
        // would stay open in `aud.SimulationSession` forever.
        await EndOwnSimulationAsync(ct).ConfigureAwait(false);
        await IdleSession.RevokeSessionAsync(HttpContext, User, "idle-client").ConfigureAwait(false);

        await IdleSession.AuditIdleSignOutAsync(HttpContext, User, minutes, by: "client").ConfigureAwait(false);

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                         .ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>"Person is acting" signal — clicks and keys that did not reach the server (D-471).</summary>
    /// <remarks>
    /// There is no body: the server itself sets the action moment (<see cref="IdleSession"/>) while checking the cookie, and
    /// the response carries the reissued cookie. Polling (GET) never does this.
    /// </remarks>
    [HttpPost("session/activity")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Activity() => NoContent();

    /// <summary>Current user and their permissions for the UI.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The client must know the permissions in advance so as not to show buttons that would
    /// give 403 anyway.
    /// </remarks>
    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType<CurrentUserDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var view = await currentUserHandler.HandleAsync(ct).ConfigureAwait(false);

        // ⚠ The type is named EXPLICITLY, not an anonymous object. OpenAPI does not
        // describe an anonymous type, the client cannot be typed — and that is how the
        // `displayName` vs `userName` mismatch appeared, because of which the header did not
        // show the user's name (`A7-05`).
        //
        // The "password issued one-time" flag is SESSION state, not part of the permission profile:
        // it lives in the cookie and is cleared only by a password change.
        return Ok(new CurrentUserDto(
            view.UserId,
            view.UserName,
            view.Language,
            MustChangePassword,
            view.Permissions,
            view.Grants,
            view.Denies,
            view.IsSimulation,
            view.SimulatedForUserId,
            view.SimulatedForUserName,
            view.SimulationSessionId,
            await idleTimeout.GetMinutesAsync(ct).ConfigureAwait(false),
            view.OwnsDocumentsIn));
    }

    /// <summary>Closes the simulation session of THIS sign-in if the user opened it themselves (V-06, PT2-1).</summary>
    /// <param name="ct">Cancellation token.</param>
    private async Task EndOwnSimulationAsync(CancellationToken ct)
    {
        if (currentUser.SimulationSessionId is { } sessionId
            && await simulation.GetActorAsync(sessionId, ct).ConfigureAwait(false) is { } actor
            && actor == currentUser.UserId)
        {
            await simulation.EndAsync(sessionId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the simulation session of the OLD cookie when a sign-in issues a new one (S1-04, audit 5).
    /// </summary>
    /// <remarks>
    /// ⛔ A new sign-in issues a cookie without a session, while the old session stayed open in <c>aud.SimulationSession</c>:
    /// the log would claim that the administrator is still looking through someone else's eyes (the same thing V-06 closed for sign-out).
    /// The cookie is read explicitly, not from <c>HttpContext.User</c>: on a Windows sign-in that holds the Negotiate principal. Only
    /// ITS OWN session is closed (actor = owner of the old cookie) — as in <see cref="Logout"/>; an invalid cookie — nothing.
    /// </remarks>
    private async Task EndSimulationOfPreviousCookieAsync(CancellationToken ct)
    {
        var previous = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)
            .ConfigureAwait(false);
        if (previous.Principal is not { } principal
            || !long.TryParse(
                principal.FindFirstValue(AuthenticationSetup.SimulationSessionClaim),
                NumberStyles.None, CultureInfo.InvariantCulture, out var sessionId)
            || !int.TryParse(
                principal.FindFirstValue(AuthenticationSetup.UserIdClaim),
                NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId))
        {
            return;
        }

        if (await simulation.GetActorAsync(sessionId, ct).ConfigureAwait(false) is { } actor && actor == ownerId)
        {
            await simulation.EndAsync(sessionId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the requirement to change the password is set in the current cookie.</summary>
    private bool MustChangePassword
        => string.Equals(
            User.FindFirstValue(AuthenticationSetup.MustChangePasswordClaim),
            "1",
            StringComparison.Ordinal);

    /// <summary>
    /// Client address for the sign-in log.
    /// </summary>
    /// <remarks>
    /// ⛔ PSS-24: the same determinant as in the rate limit (<see cref="Ecr.Api.Security.ForwardedClientAddress"/>), not
    /// <c>Connection.RemoteIpAddress</c>: behind a trusted proxy the log and the limit would otherwise see different "clients".
    /// </remarks>
    private string? RemoteIp => clientAddress.AddressOf(HttpContext);

    /// <summary>Socket address for the sign-in log: written to the details only when it differs from <see cref="RemoteIp"/>.</summary>
    private string? SocketIp => Ecr.Api.Security.ForwardedClientAddress.SocketAddressOf(HttpContext);

    /// <summary>Signs **the same** cookie for both providers (FR-6.1).</summary>
    private Task SignInAsync(LoginResult result)
    {
        var claims = new List<Claim>
        {
            new(AuthenticationSetup.UserIdClaim, result.UserId.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, result.UserName),
            new(AuthenticationSetup.SecurityStampClaim, result.SecurityStamp),
        };

        if (result.MustChangePassword)
        {
            claims.Add(new Claim(AuthenticationSetup.MustChangePasswordClaim, "1"));
        }

        // ⛔ Without this, group roles do NOT work at all (`P-02`): on subsequent
        // requests `ICurrentUser.GroupSids` reads THIS cookie, not the Negotiate
        // ticket. Only the intersection of the ticket with the assignments (0–5
        // values) is stored, not the whole ticket: hundreds of SIDs do not fit in a ~4 KB cookie.
        // ⚠ Cost: a change of AD membership and the first assignment to a new group take effect
        // from the next sign-in (FR-6.15a); revocation — immediately, because the profile
        // reads assignments from the database.
        claims.AddRange(result.GroupSids.Select(sid => new Claim(ClaimTypes.GroupSid, sid)));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

        return HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    private static object Describe(LoginResult result)
        => new
        {
            userId = result.UserId,
            userName = result.UserName,
            displayName = result.DisplayName,
            mustChangePassword = result.MustChangePassword,
        };
}

/// <summary>Local sign-in request.</summary>
public sealed record LocalLoginRequest(string UserName, string Password);

/// <summary>Current user profile for the client.</summary>
/// <param name="UserId">Identifier.</param>
/// <param name="UserName">Name to show in the header.</param>
/// <param name="Language">Interface language from the profile.</param>
/// <param name="MustChangePassword">One-time password: until changed, only change and sign-out are available (FR-6.18).</param>
/// <param name="Permissions">Functional permissions; buttons are hidden by them.</param>
/// <param name="Grants">Resource grants: <c>"{ResourceKind}:{Id}"</c> → level.</param>
/// <param name="Denies">Explicit denials; <c>IsDeny</c> always wins.</param>
/// <param name="IsSimulation">"Through the user's eyes" simulation session (FR-6.16a).</param>
/// <param name="SimulatedForUserId">Who is being simulated; <c>null</c> — not a simulation.</param>
/// <param name="SimulatedForUserName">Name of the one being simulated — for the "Viewing as …" banner (V-06).</param>
/// <param name="SimulationSessionId">Simulation session of this sign-in — to end it from any tab.</param>
/// <param name="OwnsDocumentsIn">P-1129-ACCESS: owner-mode projects where the user sees only own documents (role on the project, no Document.ViewAll).</param>
/// <param name="IdleTimeoutMinutes">Sign-out after this many minutes without actions (D-471); the warning comes a minute before. <c>/me</c> always fills it.</param>
public sealed record CurrentUserDto(
    int UserId,
    string? UserName,
    string Language,
    bool MustChangePassword,
    IReadOnlyList<string> Permissions,
    IReadOnlyDictionary<string, string> Grants,
    IReadOnlyList<string> Denies,
    bool IsSimulation,
    int? SimulatedForUserId,
    string? SimulatedForUserName = null,
    long? SimulationSessionId = null,
    int? IdleTimeoutMinutes = null,
    IReadOnlyList<int>? OwnsDocumentsIn = null);
