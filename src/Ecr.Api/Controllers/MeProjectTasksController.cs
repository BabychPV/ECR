using Ecr.Application.Projects.MyTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ project-window (stage 6, §9 item 5): "My tasks" - project tasks awaiting the current user.</summary>
[ApiController]
[Route("api/v1/me/project-tasks")]
[Authorize]
public sealed class MeProjectTasksController(ListMyProjectTasksHandler tasks) : ControllerBase
{
    /// <summary>
    /// Project tasks, computed on the fly (they disappear as soon as the condition is met): <c>ActivateProject</c> - draft of next
    /// year, the caller is a recipient of year-transition notifications with the "My tasks" channel; <c>ArchiveSheets</c> - the window is closed,
    /// and the year is not archived because of unsubmitted or unapproved sheets (the caller manages the project and sees all documents);
    /// <c>AssignYearSource</c> - the project flow lacks a source project of documents for the year (the caller manages the project).
    /// Only projects the caller can see; without forbidden ones.
    /// </summary>
    /// <param name="limit">Page size 1..200 (default 50).</param>
    /// <param name="cursor">Cursor from the previous response.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ProjectTasksDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(
        [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await tasks.HandleAsync(limit, cursor, ct).ConfigureAwait(false));
}
