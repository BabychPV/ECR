using Ecr.Application.Notifications;
using Ecr.Domain.Entities.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Notification channels (<c>BE-33</c>). Right <c>System.ManageNotifications</c>.</summary>
/// <remarks>⛔ No response contains the secret - only <c>hasSecret</c>.</remarks>
[ApiController]
[Route("api/v1/notifications/channels")]
[Authorize]
public sealed class NotificationChannelsController(
    ListNotificationChannelsHandler list,
    SaveNotificationChannelHandler save,
    DeleteNotificationChannelHandler delete,
    ReplaceNotificationChannelSecretHandler secret,
    TestNotificationChannelHandler test) : ControllerBase
{
    /// <summary>All channels by name.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<NotificationChannelView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Creates an enabled channel without a secret.</summary>
    [HttpPost]
    [ProducesResponseType<NotificationChannelView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateNotificationChannelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await save
            .CreateAsync(request.Kind, request.Name, request.Settings, ct).ConfigureAwait(false);

        return Created(new Uri("/api/v1/notifications/channels", UriKind.Relative), created);
    }

    /// <summary>Changes the name, state and non-secret parameters.</summary>
    /// <remarks>
    /// ⛔ <c>settings.host</c>, <c>port</c>, <c>useTls</c>, <c>from</c> are not
    /// accepted: the SMTP transport is an application setting, and a channel does not
    /// override it (<c>422 ECR-REQ-0422</c>).
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<NotificationChannelView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(
        int id, [FromBody] UpdateNotificationChannelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await save
            .UpdateAsync(id, request.Name, request.IsEnabled, request.Settings, ct).ConfigureAwait(false));
    }

    /// <summary>Deletes a channel together with its rules; the delivery journal remains.</summary>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Replaces the secret (SMTP password or Teams webhook URL); empty - removes it.</summary>
    /// <remarks>
    /// ⛔ Webhook URL: only <c>https</c> and a host from the list
    /// <c>Notifications:WebhookAllowedHostSuffixes</c>, otherwise <c>422 ECR-REQ-0422</c>.
    /// </remarks>
    [HttpPut("{id:int}/secret")]
    [ProducesResponseType<NotificationChannelView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceSecret(
        int id, [FromBody] ReplaceNotificationChannelSecretRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await secret.HandleAsync(id, request.Secret, ct).ConfigureAwait(false));
    }

    /// <summary>Sends a test message; a channel refusal is <c>ok: false</c>, not a request error.</summary>
    [HttpPost("{id:int}/test")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Ecr.Api.Security.SmtpTestRateLimitPolicy.PolicyName)]
    [ProducesResponseType<NotificationTestResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Test(int id, CancellationToken ct)
        => Ok(await test.HandleAsync(id, ct).ConfigureAwait(false));
}

/// <summary>Body for creating a channel.</summary>
/// <param name="Kind">Transport; does not change after creation.</param>
/// <param name="Name">Name, unique among channels.</param>
/// <param name="Settings">Non-secret parameters; transport fields - <c>422</c>.</param>
public sealed record CreateNotificationChannelRequest(
    NotificationChannelKind Kind, string Name, NotificationChannelSettingsInput? Settings = null);

/// <summary>Body for changing a channel.</summary>
/// <param name="Name">Name.</param>
/// <param name="IsEnabled">Whether enabled.</param>
/// <param name="Settings">Non-secret parameters; transport fields - <c>422</c>.</param>
public sealed record UpdateNotificationChannelRequest(
    string Name, bool IsEnabled, NotificationChannelSettingsInput? Settings = null);

/// <summary>Body for replacing the secret.</summary>
/// <param name="Secret">New secret; <c>null</c> or empty - remove.</param>
public sealed record ReplaceNotificationChannelSecretRequest(string? Secret);
