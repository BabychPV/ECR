// src/Ecr.Api/Controllers/SessionSettingsController.cs
using Ecr.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Session settings (<c>D-471</c>): sign-out after N minutes of inactivity. Right <c>Security.ManageUsers</c>.
/// </summary>
[ApiController]
[Route("api/v1/security/session-settings")]
[Authorize]
public sealed class SessionSettingsController(
    GetSessionSettingsHandler get, SaveSessionSettingsHandler save) : ControllerBase
{
    /// <summary>Current value and limits.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<SessionSettingsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await get.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Changes the inactivity limit; takes effect without restart and for current sessions.</summary>
    /// <param name="request">New value.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut]
    [ProducesResponseType<SessionSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put([FromBody] SessionSettingsInput request, CancellationToken ct)
        => Ok(await save.HandleAsync(request, ct).ConfigureAwait(false));
}
