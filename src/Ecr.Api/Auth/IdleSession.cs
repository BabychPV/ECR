using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Api.Auth;

/// <summary>
/// Sign-out after inactivity, held by the SERVER (<c>D-471</c>).
/// </summary>
/// <remarks>
/// ⛔ Why the client alone is not enough. The cookie's sliding lifetime (<c>Auth:SlidingHours</c>, 8 h) is extended by ANY
/// request, and an open tab polls the server continuously (task summary, "My tasks", recalculation progress,
/// notifications). So a forgotten tab or a stolen cookie that is merely "kept alive" by polling lived to the absolute
/// limit of 12 h (S21). Now the cookie carries the moment of the last HUMAN action (<see cref="LastActivityClaim"/>), and
/// every authenticated request checks it against the current limit (<see cref="IIdleTimeoutPolicy"/>).
///
/// ⚠ What counts as a human action: only state-changing requests (POST/PUT/PATCH/DELETE) without the
/// <see cref="BackgroundHeader"/> header. GET/HEAD — NEVER, no matter who sends them: polling in the client is a GET, and
/// a tab that only polls does not extend the session even when some hook forgot to mark itself as background.
/// Clicks and keys that do not go to the server are reported explicitly by the client — <c>POST /api/v1/session/activity</c>.
///
/// ⚠ State lives in the cookie itself, not in a sessions table: there is no server-side session list (S21), no migration is needed, and
/// two nodes behind a balancer (D-32) see the same moment. The cookie is reissued only on human actions and
/// no more often than <see cref="RenewAfter"/> (except an explicit activity signal) — not on every request.
/// </remarks>
public static partial class IdleSession
{
    /// <summary>Claim with the moment of the last human action (Unix seconds, UTC).</summary>
    public const string LastActivityClaim = "ecr:act";

    /// <summary>Header the client uses to mark a background state-changing request (not a human action).</summary>
    public const string BackgroundHeader = "X-Ecr-Background";

    /// <summary>Path of the explicit activity signal.</summary>
    public const string ActivityPath = "/api/v1/session/activity";

    /// <summary>Denial key "session ended due to inactivity".</summary>
    public const string IdleTimeoutMessageKey = "err.ECR-AUTH-0401.idleTimeout";

    /// <summary>Security log event type "sign-out".</summary>
    public const string SignedOutEventType = "SignedOut";

    /// <summary>How often to reissue the cookie on ordinary human actions.</summary>
    public static readonly TimeSpan RenewAfter = TimeSpan.FromSeconds(60);

    /// <summary>Request marker: the session was just rejected due to inactivity (the value is the limit in minutes).</summary>
    internal const string ExpiredItem = "ecr:idleExpiredMinutes";

    /// <summary>Whether the request is a human action (and not polling or a background action).</summary>
    /// <param name="request">Request.</param>
    public static bool IsUserActivity(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return !HttpMethods.IsGet(request.Method)
               && !HttpMethods.IsHead(request.Method)
               && !HttpMethods.IsOptions(request.Method)
               && !HttpMethods.IsTrace(request.Method)
               && !request.Headers.ContainsKey(BackgroundHeader);
    }

    /// <summary>Sets the action moment at sign-in (the first cookie signing).</summary>
    /// <param name="identity">The identity being signed.</param>
    /// <param name="now">Current moment.</param>
    internal static void StampOnSignIn(ClaimsIdentity identity, DateTimeOffset now)
    {
        if (!identity.HasClaim(c => c.Type == LastActivityClaim))
        {
            identity.AddClaim(new Claim(LastActivityClaim, ToUnix(now)));
        }
    }

    /// <summary>
    /// Checks inactivity; <c>false</c> — the session was rejected (cookie erased, sign-out written to the log).
    /// </summary>
    /// <param name="context">Cookie validation context.</param>
    /// <param name="now">Current moment.</param>
    internal static async Task<bool> ValidateAsync(CookieValidatePrincipalContext context, DateTimeOffset now)
    {
        var principal = context.Principal;
        if (principal is null)
        {
            return true;
        }

        var http = context.HttpContext;
        var policy = http.RequestServices.GetRequiredService<IIdleTimeoutPolicy>();
        var minutes = await policy.GetMinutesAsync(http.RequestAborted).ConfigureAwait(false);

        // ⚠ A cookie issued before the limit appeared has no action moment — count from sign-in.
        var last = ReadUnix(principal, LastActivityClaim) ?? ReadUnix(principal, AuthenticationSetup.AuthTimeClaim) ?? now;

        if (now - last >= TimeSpan.FromMinutes(minutes))
        {
            http.Items[ExpiredItem] = minutes;
            context.RejectPrincipal();
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
            await EndSimulationAsync(http, principal).ConfigureAwait(false); // PT2-1

            // PT2-1: a copy of this cookie with a fresher action moment (it was "kept alive" by requests) dies together with the session.
            await RevokeSessionAsync(http, principal, "idle-server").ConfigureAwait(false);
            await AuditIdleSignOutAsync(http, principal, minutes, by: "server").ConfigureAwait(false);
            return false;
        }

        if (IsUserActivity(http.Request)
            && (IsActivitySignal(http.Request) || now - last >= RenewAfter))
        {
            var claims = principal.Claims
                .Where(c => c.Type != LastActivityClaim)
                .Select(c => new Claim(c.Type, c.Value))
                .Append(new Claim(LastActivityClaim, ToUnix(now)));

            context.ReplacePrincipal(new ClaimsPrincipal(
                new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
            context.ShouldRenew = true;
        }

        return true;
    }

    /// <summary>
    /// Denial on a protected route after a session rejected due to inactivity: <c>401 ECR-AUTH-0401</c>
    /// with the key <see cref="IdleTimeoutMessageKey"/> and the limit, instead of an empty 401 "not signed in".
    /// </summary>
    /// <param name="http">Request.</param>
    internal static void ThrowIfExpired(HttpContext http)
    {
        if (http.Items.TryGetValue(ExpiredItem, out var raw) && raw is int minutes)
        {
            throw new Application.Errors.AccessDeniedException(
                ErrorCodes.Unauthorized,
                $"Сеанс завершено: {minutes} хв без дій.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = IdleTimeoutMessageKey,
                    ["idleMinutes"] = minutes,
                });
        }
    }

    /// <summary>Writes the inactivity sign-out to the security log — once per session.</summary>
    /// <param name="http">Request.</param>
    /// <param name="principal">Principal of the session being ended.</param>
    /// <param name="minutes">Current limit.</param>
    /// <param name="by">Who noticed: <c>server</c> (a request after the limit) or <c>client</c> (the tab timer).</param>
    /// <remarks>
    /// ⚠ One session — one entry: after the limit several polls with the same cookie may be in flight, and all
    /// browser tabs reach the limit together. The key is the user and the sign-in moment (session identity).
    /// On two nodes (D-32) the entry may be doubled — acceptable: the log tells the truth, just twice.
    /// </remarks>
    internal static Task AuditIdleSignOutAsync(HttpContext http, ClaimsPrincipal principal, int minutes, string by)
    {
        var authTime = principal.FindFirstValue(AuthenticationSetup.AuthTimeClaim) ?? "-";
        var userId = principal.FindFirstValue(AuthenticationSetup.UserIdClaim);
        var cache = http.RequestServices.GetRequiredService<IMemoryCache>();
        var key = $"idle-signout:{userId}:{authTime}";

        if (cache.TryGetValue(key, out _))
        {
            return Task.CompletedTask;
        }

        cache.Set(key, true, TimeSpan.FromMinutes(15));
        return AuditSignOutAsync(http, principal, new { reason = "idle", by, idleTimeoutMinutes = minutes });
    }

    /// <summary>Writes the sign-out to the security log (a fact event, outside a transaction).</summary>
    /// <param name="http">Request.</param>
    /// <param name="principal">Session principal.</param>
    /// <param name="details">Details; must include <c>reason</c>.</param>
    internal static async Task AuditSignOutAsync(HttpContext http, ClaimsPrincipal principal, object details)
    {
        if (!int.TryParse(
                principal.FindFirstValue(AuthenticationSetup.UserIdClaim), NumberStyles.None,
                CultureInfo.InvariantCulture, out var userId))
        {
            return;
        }

        var services = http.RequestServices;
        try
        {
            var audit = services.GetRequiredService<IAuditWriter>();
            var correlation = services.GetService<ICurrentUser>()?.CorrelationId;
            await audit.WriteIndependentSecurityEventAsync(
                new SecurityEventRecord(
                    services.GetRequiredService<Ecr.Domain.Abstractions.IClock>().UtcNow, SignedOutEventType, TargetUserId: userId, TargetRoleId: null,
                    JsonSerializer.Serialize(details, Json), userId, correlation),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // ⛔ A log failure does not bring the session back to life: the sign-out has already happened, the trace goes to the log.
            LogAuditFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger("Ecr.Auth"), failure, userId);
        }
    }

    /// <summary>Whether this cookie's session has been revoked (PT2-1). A cookie without a session identifier is not revoked.</summary>
    /// <param name="context">Cookie validation context.</param>
    internal static async Task<bool> IsRevokedAsync(CookieValidatePrincipalContext context)
    {
        if (!Guid.TryParseExact(
                context.Principal?.FindFirstValue(AuthenticationSetup.SessionIdClaim), "N", out var sessionId))
        {
            return false;
        }

        var http = context.HttpContext;
        return await http.RequestServices.GetRequiredService<Ecr.Infrastructure.Security.SessionRevocations>()
            .IsRevokedAsync(sessionId, http.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// PT2-1: revokes this cookie's session — the server no longer accepts its copies; the user's other sessions live (D-471).
    /// </summary>
    /// <param name="http">Request.</param>
    /// <param name="principal">Subject of the cookie whose session is being revoked.</param>
    /// <param name="reason"><c>idle-client</c> or <c>idle-server</c>.</param>
    /// <remarks>A write failure does not bring this request's cookie back to life (it is already erased) — the trace goes to the log.</remarks>
    internal static async Task RevokeSessionAsync(HttpContext http, ClaimsPrincipal principal, string reason)
    {
        if (!Guid.TryParseExact(principal.FindFirstValue(AuthenticationSetup.SessionIdClaim), "N", out var sessionId)
            || !int.TryParse(
                principal.FindFirstValue(AuthenticationSetup.UserIdClaim),
                NumberStyles.None, CultureInfo.InvariantCulture, out var userId))
        {
            return;
        }

        // The row is needed exactly until the session's absolute limit: after that the cookie is dead without it anyway.
        var signedInAt = ReadUnix(principal, AuthenticationSetup.AuthTimeClaim)?.UtcDateTime
                         ?? http.RequestServices.GetRequiredService<Ecr.Domain.Abstractions.IClock>().UtcNow;
        var expiresAt = signedInAt + AuthenticationSetup.AbsoluteSessionLifetime;

        try
        {
            await http.RequestServices.GetRequiredService<Ecr.Infrastructure.Security.SessionRevocations>()
                .RevokeAsync(sessionId, userId, expiresAt, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogSessionNotRevoked(
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Ecr.Auth"), failure, userId);
        }
    }

    /// <summary>
    /// PT2-1: the expired cookie carried a simulation session — close it, otherwise it stays open in
    /// <c>aud.SimulationSession</c> forever (the same thing V-06 closed for a normal sign-out).
    /// </summary>
    /// <param name="http">Request.</param>
    /// <param name="principal">Subject of the expired cookie.</param>
    /// <remarks>Only ITS OWN session is closed (actor = cookie owner). A failure does not bring the session back — the trace goes to the log.</remarks>
    private static async Task EndSimulationAsync(HttpContext http, ClaimsPrincipal principal)
    {
        if (!long.TryParse(
                principal.FindFirstValue(AuthenticationSetup.SimulationSessionClaim),
                NumberStyles.None, CultureInfo.InvariantCulture, out var sessionId)
            || !int.TryParse(
                principal.FindFirstValue(AuthenticationSetup.UserIdClaim),
                NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId))
        {
            return;
        }

        try
        {
            var simulation = http.RequestServices.GetRequiredService<ISimulationService>();
            if (await simulation.GetActorAsync(sessionId, CancellationToken.None).ConfigureAwait(false) is { } actor
                && actor == ownerId)
            {
                await simulation.EndAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogSimulationNotEnded(
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Ecr.Auth"), failure, sessionId, ownerId);
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static bool IsActivitySignal(HttpRequest request)
        => string.Equals(request.Path.Value, ActivityPath, StringComparison.OrdinalIgnoreCase);

    private static string ToUnix(DateTimeOffset at)
        => at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadUnix(ClaimsPrincipal principal, string type)
        => long.TryParse(principal.FindFirst(type)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
            ? DateTimeOffset.FromUnixTimeSeconds(s)
            : null;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Вихід через бездіяльність: сеанс симуляції {SessionId} користувача {UserId} не закрито.")]
    private static partial void LogSimulationNotEnded(ILogger logger, Exception exception, long sessionId, int userId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Вихід через бездіяльність: сеанс користувача {UserId} не відкликано — копія cookie чинна до своєї межі.")]
    private static partial void LogSessionNotRevoked(ILogger logger, Exception exception, int userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Security journal: logout of user {UserId} was not recorded.")]
    private static partial void LogAuditFailed(ILogger logger, Exception exception, int userId);
}
