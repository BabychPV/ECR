using Ecr.Application.Calculations.Sources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ P4: direct-reference source templates (<c>DOCVALUE</c>) — gate state and recalculation of dependents.</summary>
[ApiController]
[Route("api/v1/document-sources")]
[Authorize]
public sealed class DocumentSourcesController(
    ListDocumentSourcesHandler list,
    SwitchDocumentSourceStateHandler switchState,
    SwitchDocumentSourceFlagsHandler switchFlags) : ControllerBase
{
    /// <summary>List of sources.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DocumentSourceDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<DocumentSourceDto>>> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Switches the source's gate state and queues recalculation of dependents.</summary>
    /// <param name="templateId">Source template.</param>
    /// <param name="request">New state.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{templateId:int}/source-state")]
    [ProducesResponseType<SwitchDocumentSourceStateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SwitchDocumentSourceStateResponse>> SwitchState(
        int templateId, [FromBody] SwitchDocumentSourceStateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await switchState.HandleAsync(templateId, request, ct).ConfigureAwait(false));
    }

    /// <summary>Emergency switch for recalculating dependents.</summary>
    /// <param name="templateId">Source template.</param>
    /// <param name="request">New value.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{templateId:int}/flags")]
    [ProducesResponseType<SwitchDocumentSourceFlagsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SwitchDocumentSourceFlagsResponse>> SwitchFlags(
        int templateId, [FromBody] SwitchDocumentSourceFlagsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await switchFlags.HandleAsync(templateId, request, ct).ConfigureAwait(false));
    }
}
