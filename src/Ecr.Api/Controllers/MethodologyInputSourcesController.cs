using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ all1217-pi-data-flow (PI-FLOW v2): where a methodology gets its data - a separate controller, so as not to touch
/// <see cref="MethodologiesController"/> (formulas and drafts are handled by other lines).
/// </summary>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologyInputSourcesController(
    MethodologyInputSourcesHandler handler,
    MethodologyVersionScope scope) : ControllerBase
{
    /// <summary>
    /// For each field read by the version script - the source entities (PI etc.) that populate it; and the methodology's calculation
    /// flows with a source entity. Read-only; right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/input-sources")]
    [ProducesResponseType<MethodologyInputSourcesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyInputSourcesDto>> InputSources(int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, MethodologyInputSourcesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await handler.HandleAsync(id, vid, ct).ConfigureAwait(false));
    }
}
