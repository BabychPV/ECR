// src/Ecr.Api/Controllers/SmtpSettingsController.cs
using Ecr.Application.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// SMTP settings set by the administrator (<c>D-263</c>). Right <c>System.ManageNotifications</c>.
/// ⛔ The password is write-only: accepted in PUT, absent from every response — only <c>hasPassword</c>.
/// </summary>
[ApiController]
[Route("api/v1/notifications/smtp")]
[Authorize]
public sealed class SmtpSettingsController(
    GetSmtpSettingsHandler get, SaveSmtpSettingsHandler save, TestSmtpSettingsHandler test) : ControllerBase
{
    /// <summary>Current settings (without the password).</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<SmtpSettingsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await get.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Replaces the settings; an empty password means do not change.</summary>
    /// <param name="request">New values.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut]
    [ProducesResponseType<SmtpSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put([FromBody] SmtpSettingsInput request, CancellationToken ct)
        => Ok(await save.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>Test email to the given address using the effective settings.</summary>
    /// <param name="request">Recipient.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("test")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Ecr.Api.Security.SmtpTestRateLimitPolicy.PolicyName)]
    [ProducesResponseType<NotificationTestResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Test([FromBody] SmtpTestRequest request, CancellationToken ct)
        => Ok(await test.HandleAsync(request, ct).ConfigureAwait(false));
}