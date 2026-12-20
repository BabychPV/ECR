using Ecr.Application.Calculations.Sources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ P4: шаблони-джерела прямого посилання (<c>DOCVALUE</c>) — стан-ворота й перерахунок залежних.</summary>
[ApiController]
[Route("api/v1/document-sources")]
[Authorize]
public sealed class DocumentSourcesController(
    ListDocumentSourcesHandler list,
    SwitchDocumentSourceStateHandler switchState,
    SwitchDocumentSourceFlagsHandler switchFlags) : ControllerBase
{
    /// <summary>Перелік джерел.</summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DocumentSourceDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<DocumentSourceDto>>> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Перемикає стан-ворота джерела й ставить перерахунок залежних.</summary>
    /// <param name="templateId">Шаблон-джерело.</param>
    /// <param name="request">Новий стан.</param>
    /// <param name="ct">Токен скасування.</param>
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

    /// <summary>Аварійний вимикач перерахунку залежних.</summary>
    /// <param name="templateId">Шаблон-джерело.</param>
    /// <param name="request">Нове значення.</param>
    /// <param name="ct">Токен скасування.</param>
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
