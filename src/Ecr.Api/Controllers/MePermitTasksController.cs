using Ecr.Application.Permits.MyTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>F295: "My tasks" - the permits the current user has to replace.</summary>
[ApiController]
[Route("api/v1/me/permit-tasks")]
[Authorize]
public sealed class MePermitTasksController(ListMyPermitTasksHandler tasks) : ControllerBase
{
    /// <summary>
    /// Permits that documents use and nothing follows, ended or ending within 30 days, the most urgent first. Rights: <c>Registry.View</c>
    /// and <c>Registry.EditData</c> (or a grant to write the type); only documents that the caller sees count. Computed on the fly: the row is
    /// gone as soon as the replacement is active.
    /// </summary>
    /// <param name="limit">Rows at most, 1..200 (50 by default).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<PermitTasksDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get([FromQuery] int? limit, CancellationToken ct)
        => Ok(await tasks.HandleAsync(limit, ct).ConfigureAwait(false));
}
