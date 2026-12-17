using Ecr.Application.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): об'єкти RTQP джерела для майстра «Add PI data» — колонки вʼюхи чи табличної
/// функції і попередній перегляд перших рядків. Лише читання (<c>D-44</c>); право <c>Integration.Manage</c>.
/// </summary>
[ApiController]
[Route("api/v1/data-sources/{id:int}/objects")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.DataSource)] // ✎ L-рев'ю #1300 MED-4: у кошику — не змінюється й не запускається
public sealed class SourceObjectsController(SourceObjectCatalogHandler handler) : ControllerBase
{
    /// <summary>Колонки вʼюхи (<c>TemplateView</c>) чи табличної функції (<c>TableFunction</c>) з підказками ролей.</summary>
    /// <param name="id">Джерело.</param>
    /// <param name="kind">Вид об'єкта з каталогу.</param>
    /// <param name="name">Ім'я об'єкта з каталогу.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("columns")]
    [ProducesResponseType<IReadOnlyList<SourceObjectColumnDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Columns(int id, [FromQuery] string? kind, [FromQuery] string? name, CancellationToken ct)
        => Ok(await handler.ColumnsAsync(id, kind, name, ct).ConfigureAwait(false));

    /// <summary>
    /// Перші рядки вʼюхи (від найновішого за колонкою ролі Start) чи власного запиту RTQP; нічого не зберігається.
    /// </summary>
    /// <param name="id">Джерело.</param>
    /// <param name="request">Вʼюха або запит, кількість рядків, вікно.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("preview")]
    [ProducesResponseType<SourceObjectPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Preview(int id, [FromBody] SourceObjectPreviewRequest request, CancellationToken ct)
        => Ok(await handler.PreviewAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ all1217-pi-data-flow: повні шляхи ієрархії AF елемента (імена елементів повторюються — шлях їх розрізняє).
    /// </summary>
    /// <param name="id">Джерело.</param>
    /// <param name="elementId">Елемент (<c>ID</c> з каталогу, вузол <c>?element=</c>).</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("element-paths")]
    [ProducesResponseType<SourceElementPathsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ElementPaths(int id, [FromQuery] string? elementId, CancellationToken ct)
        => Ok(await handler.ElementPathsAsync(id, elementId, ct).ConfigureAwait(false));
}
