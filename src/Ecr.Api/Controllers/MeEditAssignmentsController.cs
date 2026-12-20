using Ecr.Application.Documents.EditAssignments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>"My tasks" by month handovers: "Assigned to me" and "Awaiting my validation".</summary>
[ApiController]
[Route("api/v1/me/edit-assignments")]
[Authorize]
public sealed class MeEditAssignmentsController(ListMyEditAssignmentsHandler mine) : ControllerBase
{
    /// <summary>
    /// My handovers: <c>role=assignee</c> - to be done; <c>role=owner</c> - awaiting my validation;
    /// without <c>role</c> - both lists. Only the caller's own rows, without the names of other assignees.
    /// </summary>
    [HttpGet]
    [ProducesResponseType<MyEditAssignmentsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(
        [FromQuery] string? role, [FromQuery] long? documentId, CancellationToken ct)
        => Ok(await mine.HandleAsync(role, documentId, ct).ConfigureAwait(false));
}
