// src/Ecr.Api/Controllers/ProjectStreamEnforcementController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 4, human decision 13.12): PI stream rules on a project — "one stream, one object"
/// (<c>doc.Project.StreamEnforcement</c>). Rights: <c>Project.Manage</c> in the project and the <c>Manage</c> grant.
/// </summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectStreamEnforcementController(
    PreviewStreamEnforcementHandler preview,
    ChangeStreamEnforcementHandler change) : ControllerBase
{
    /// <summary>
    /// Preview before switching: the current level and violations — project streams (except reference ones) also bound to a project
    /// with overlapping dates or in a different time zone. Changes nothing.
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/stream-enforcement/preview")]
    [ProducesResponseType<ProjectStreamEnforcementPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Preview(int id, CancellationToken ct)
        => Ok(await preview.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Switches the stream rules on the project with a mandatory reason. Enabling (<c>Enforced</c>) rejects with
    /// <c>409 streamEnforcementViolations</c> while violations exist; disabling (<c>Legacy</c>) does not check violations. An archived
    /// project returns 409. The change is recorded in the structural change log.
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="request">Level and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:int}/stream-enforcement")]
    [ProducesResponseType<ProjectStreamEnforcementView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Change(int id, [FromBody] ChangeStreamEnforcementRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await change.HandleAsync(id, request.Level, request.Reason, ct).ConfigureAwait(false));
    }
}
