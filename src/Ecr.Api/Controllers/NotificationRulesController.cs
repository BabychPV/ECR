using Ecr.Application.Common;
using Ecr.Application.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Notification rules and the delivery journal (<c>BE-33</c>). Right
/// <c>System.ManageNotifications</c>.
/// </summary>
/// <remarks>
/// ⚠ A separate controller from <see cref="NotificationChannelsController"/>: that one
/// is bound by route to <c>…/channels</c>, while rules and the journal sit next
/// to channels, not inside them.
/// </remarks>
[ApiController]
[Route("api/v1/notifications")]
[Authorize]
public sealed class NotificationRulesController(
    GetNotificationRulesHandler rules,
    ReplaceNotificationRulesHandler replace,
    ListNotificationDeliveriesHandler deliveries) : ControllerBase
{
    /// <summary>The whole "event x channel" matrix.</summary>
    /// <remarks>
    /// ⚠ <c>eventKinds</c> lists ALL event kinds, even those with no rule
    /// yet: an empty matrix cell means "no rule", not "such an
    /// event does not exist".
    /// </remarks>
    [HttpGet("rules")]
    [ProducesResponseType<NotificationRuleMatrix>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Rules(CancellationToken ct)
        => Ok(await rules.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Replaces the whole matrix; a cell absent from the body disappears.</summary>
    /// <remarks>
    /// ⚠ Idempotent: the same body twice gives the same state and does not duplicate
    /// rules. A rule for a non-existent channel - <c>404</c>, two cells with the same
    /// "event + channel" pair - <c>422</c>.
    /// </remarks>
    [HttpPut("rules")]
    [ProducesResponseType<NotificationRuleMatrix>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceRules(
        [FromBody] ReplaceNotificationRulesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await replace.HandleAsync(request.Rules, ct).ConfigureAwait(false));
    }

    /// <summary>Delivery journal, newest first.</summary>
    /// <remarks>
    /// ⛔ The journal has neither the channel secret nor the message body - only
    /// the event, channel, outcome and failure reason.
    ///
    /// ⚠ The page ceiling is 200 (<see cref="ListNotificationDeliveriesHandler.MaxLimit"/>),
    /// lower than the shared one: nobody reads more here, and it costs the database.
    ///
    /// ⚠ Filters are optional and narrow the QUERY, not the output: in the channel drawer
    /// the journal is opened precisely with <c>channelId</c>, and a 50-row page
    /// filtered after the fetch would return only two there.
    /// </remarks>
    /// <param name="limit">Page size 1..200; <c>0</c> - the default 50.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="channelId">Only deliveries of this channel; without it - all.</param>
    /// <param name="status">
    /// Only this outcome (<c>Sent</c>, <c>Failed</c>, <c>Suppressed</c>);
    /// an unknown value - <c>422 ECR-REQ-0422</c>, not a silent "all".
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("deliveries")]
    [ProducesResponseType<PagedResult<NotificationDeliveryView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Deliveries(
        [FromQuery] int limit,
        [FromQuery] string? cursor,
        [FromQuery] int? channelId,
        [FromQuery] string? status,
        CancellationToken ct)
        => Ok(await deliveries
            .HandleAsync(new CursorRequest(limit == 0 ? 50 : limit, cursor), channelId, status, ct)
            .ConfigureAwait(false));
}

/// <summary>Body for replacing the rule matrix.</summary>
/// <param name="Rules">Filled cells; an empty list removes all rules.</param>
public sealed record ReplaceNotificationRulesRequest(IReadOnlyList<NotificationRuleView> Rules);
