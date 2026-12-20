using System.Text.Json;
using Ecr.Application.Preferences;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Interface preferences of the current user (<c>BE-20</c>).</summary>
/// <remarks>
/// Own only: the handler takes the user from the session; there is no identifier in the
/// route. The key comes from a whitelist (<c>theme</c>, <c>density</c>, <c>language</c>,
/// <c>lastPeriodKey</c>, <c>lastProjectId</c>, <c>navbarCollapsed</c>, <c>grid.*</c>), the value is JSON up to 8 KB,
/// at most 200 keys; a violation is <c>422 ECR-REQ-0422</c>.
/// </remarks>
[ApiController]
[Route("api/v1/me/preferences")]
[Authorize]
public sealed class PreferencesController(
    ListUserPreferencesHandler list, PutUserPreferenceHandler put, DeleteUserPreferenceHandler delete)
    : ControllerBase
{
    /// <summary>All preferences of the current user, by key.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<UserPreferenceDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<UserPreferenceDto>>> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Creates or replaces a preference; the body is the JSON value itself.</summary>
    /// <param name="key">Preference key.</param>
    /// <param name="value">Value: string, number, object, array.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{key}")]
    [ProducesResponseType<UserPreferenceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<UserPreferenceDto>> Put(
        string key, [FromBody] JsonElement value, CancellationToken ct)
    {
        var raw = value.ValueKind == JsonValueKind.Undefined ? null : value.GetRawText();
        return Ok(await put.HandleAsync(key, raw, ct).ConfigureAwait(false));
    }

    /// <summary>Deletes a preference; a missing one also returns <c>204</c>.</summary>
    /// <param name="key">Preference key.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{key}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Delete(string key, CancellationToken ct)
    {
        await delete.HandleAsync(key, ct).ConfigureAwait(false);
        return NoContent();
    }
}
