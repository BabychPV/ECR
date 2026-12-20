using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ integ-calc-pi-1: views of an external source (RTQP PI SQL Client) — read-only.</summary>
/// <remarks>There is no write to the source (<c>D-44</c>); the preview is needed to configure a calculation stream.</remarks>
[ApiController]
[Route("api/v1/sources")]
[Authorize]
public sealed class SourceViewsController(CalcSubjectStreamService streams) : ControllerBase
{
    /// <summary>✎ integ-calc-pi-1: first rows of a source view (<c>Integration.Manage</c>).</summary>
    /// <param name="id">Source.</param>
    /// <param name="name">View.</param>
    /// <param name="rangeColumn">Time column; without it — the default.</param>
    /// <param name="fromUtc">From; without it — the last 31 days.</param>
    /// <param name="toUtc">To; without it — now.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/views/{name}/preview")]
    [ProducesResponseType<CalcSubjectViewPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PreviewView(
        int id, string name, [FromQuery] string? rangeColumn, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct)
        => Ok(await streams.PreviewAsync(id, name, rangeColumn, fromUtc, toUtc, ct).ConfigureAwait(false));
}
