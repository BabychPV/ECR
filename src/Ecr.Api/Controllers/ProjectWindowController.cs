// src/Ecr.Api/Controllers/ProjectWindowController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 2): project window, template rule in the project, project owner. Rights: <c>Project.Manage</c> in the
/// project and the <c>Manage</c> grant.
/// </summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectWindowController(
    PreviewProjectWindowHandler preview,
    ChangeProjectWindowHandler change,
    SetProjectTemplateRuleHandler setRule,
    SetProjectOwnerHandler setOwner) : ControllerBase
{
    /// <summary>
    /// Preview of a window change: the new window, periods and templates whose state will change today, and templates wider than the new
    /// window (saving will reject them).
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="request">New own offset; <c>null</c> means "as in the system".</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/window/preview")]
    [ProducesResponseType<ProjectWindowPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PreviewWindow(
        int id, [FromBody] ProjectWindowPreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await preview.HandleAsync(id, request.OffsetDays, ct).ConfigureAwait(false));
    }

    /// <summary>Changes the project window with a reason; then period states are caught up.</summary>
    /// <param name="id">Project.</param>
    /// <param name="request">New own offset and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:int}/window")]
    [ProducesResponseType<ProjectWindowChangeResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeWindow(
        int id, [FromBody] ChangeProjectWindowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await change.HandleAsync(id, request.OffsetDays, request.Reason, ct).ConfigureAwait(false));
    }

    /// <summary>Template rule in the project: kind, offset set, template window offset, auto-return.</summary>
    /// <param name="id">Project.</param>
    /// <param name="projectTemplateId">Template row in the project.</param>
    /// <param name="request">Rule.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:int}/templates/{projectTemplateId:int}/rule")]
    [ProducesResponseType<ProjectTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetTemplateRule(
        int id, int projectTemplateId, [FromBody] SetProjectTemplateRuleRequest request, CancellationToken ct)
        => Ok(await setRule.HandleAsync(id, projectTemplateId, request, ct).ConfigureAwait(false));

    /// <summary>Project owner; <c>null</c> clears it.</summary>
    /// <param name="id">Project.</param>
    /// <param name="request">New owner.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:int}/owner")]
    [ProducesResponseType<ProjectOwnerView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetOwner(int id, [FromBody] SetProjectOwnerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await setOwner.HandleAsync(id, request.UserId, ct).ConfigureAwait(false));
    }
}
