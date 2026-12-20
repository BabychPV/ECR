// src/Ecr.Api/Controllers/MethodologyPublicationsController.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Journal of methodology version publications (F-16, fourth UX round).</summary>
/// <remarks>
/// ⚠ A separate controller rather than an action in <c>MethodologiesController</c>: that one is
/// being fixed in parallel by another line (routes <c>{id}</c>, B-07), and a second edit of
/// the same file would mean a merge conflict. The route is the same space -
/// <c>api/v1/methodologies/{id}/…</c>.
/// </remarks>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologyPublicationsController(ListMethodologyPublicationsHandler publications)
    : ControllerBase
{
    /// <summary>Methodology version publications, newest first. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/publications")]
    [ProducesResponseType<IReadOnlyList<MethodologyPublicationEntry>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Publications(int id, CancellationToken ct)
        => Ok(await publications.HandleAsync(id, ct).ConfigureAwait(false));
}
