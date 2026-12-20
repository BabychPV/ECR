using Ecr.Application.Registries.Impact;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Freshness of results after a registry edit (RT-25, FEATURE-REGISTRY-TABLES §5.10).
/// </summary>
/// <remarks>
/// ⚠ A separate controller: <see cref="RegistriesController"/> already carries seventeen handlers, while here
/// its own slice grows — reading affected documents and (as a next step) queueing a recalculation.
/// </remarks>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistryImpactController(GetRegistryImpactHandler impact, RecalculateImpactedHandler recalculate) : ControllerBase
{
    /// <summary>
    /// Документи ВІДКРИТИХ періодів, чиї результати пораховано методологією, що читає довідник.
    /// Права <c>Registry.View</c> і <c>Calculation.View</c> (у проєкті документа).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Closed periods are never returned; this call does not queue a recalculation.</remarks>
    [HttpGet("{code}/impact")]
    [ProducesResponseType<RegistryImpactResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryImpactResponse>> Impact(string code, CancellationToken ct)
        => Ok(await impact.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Ставить перерахунок зачеплених документів у чергу. Права <c>Calculation.Recalculate</c> у проєкті
    /// кожного документа і доступ до довідника.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Documents from the <c>impact</c> list (<c>null</c> means all accessible) and a reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <c>202</c>: рахує черга, а не запит. Один <c>jobId</c> на набір; стан — GET /api/v1/jobs/{jobId}.
    /// </remarks>
    [HttpPost("{code}/recalculate-impacted")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RecalculateImpacted(
        string code, [FromBody] RecalculateImpactedRequest request, CancellationToken ct)
    {
        var jobId = await recalculate.HandleAsync(code, request, ct).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }
}