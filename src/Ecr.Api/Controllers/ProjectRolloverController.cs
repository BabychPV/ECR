// src/Ecr.Api/Controllers/ProjectRolloverController.cs
using Ecr.Application.Projects.Rollover;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (plan 12.12, stage 5, §8.3, §8.5): rolling a project over to the next year — state and the "Create a draft
/// of the next year" action. Rights are checked by the handlers.
/// </summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectRolloverController(ProjectRolloverHandlers handlers) : ControllerBase
{
    /// <summary>Year rollover state: previous and next year, whether a draft was created, the proposed code.</summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/rollover")]
    [ProducesResponseType<ProjectRolloverView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
        => Ok(await handlers.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates the next-year project as a draft: settings, templates, routes, accesses, stream bindings — same as in
    /// this project; documents and data are not carried over.
    /// </summary>
    /// <param name="id">Predecessor project.</param>
    /// <param name="request">Successor code (optional).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/rollover")]
    [ProducesResponseType<ProjectRolloverView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(int id, [FromBody] CreateNextYearProjectRequest? request, CancellationToken ct)
        => Ok(await handlers.CreateAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Saves the year rollover settings on the project (<c>null</c> — as in the system).</summary>
    /// <param name="id">Project.</param>
    /// <param name="request">New values.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("{id:int}/rollover/settings")]
    [ProducesResponseType<ProjectRolloverView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SaveSettings(int id, [FromBody] SaveProjectRolloverSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveSettingsAsync(id, request, ct).ConfigureAwait(false));
}
