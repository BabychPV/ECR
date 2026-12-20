// src/Ecr.Api/Controllers/ProjectWindowSettingsController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 2): system default project window offset and the switch for auto-returning months after the year ends.
/// Right: global <c>Project.Manage</c> (like creating projects and period policies).
/// </summary>
[ApiController]
[Route("api/v1/settings/project-window")]
[Authorize]
public sealed class ProjectWindowSettingsController(ProjectWindowSettingsHandlers handlers) : ControllerBase
{
    /// <summary>Current values and limits.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ProjectWindowSettingsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await handlers.GetAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Preview: "as in the system" projects whose windows will shift (year not ended), those whose current number will become
    /// their own (year ended), and templates that block the change (wider than the new window of their project).
    /// </summary>
    /// <param name="request">New values.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("preview")]
    [ProducesResponseType<ProjectWindowSettingsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Preview([FromBody] ProjectWindowSettingsInput request, CancellationToken ct)
        => Ok(await handlers.PreviewAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Saves with a reason; "as in the system" projects with an ended year get the current number as their own. A template wider
    /// than the new window of its project returns 409 with a list. Period states are not maintained here — the states job does that.
    /// </summary>
    /// <param name="request">New values and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut]
    [ProducesResponseType<ProjectWindowSettingsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put([FromBody] SaveProjectWindowSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(request, ct).ConfigureAwait(false));
}
