// src/Ecr.Api/Controllers/ColumnDefsController.cs
using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Пошук колонок за назвою чи кодом, наскрізь по всіх версіях шаблонів
/// (директива "пошук колонки за назвою замість голого ColumnDefId").
/// </summary>
/// <remarks>
/// ⛔ A separate controller, not a route under <c>template-versions/{id}</c>:
/// the methodology binding (<c>SaveCalculationBindingHandler</c>) is not limited to
/// ONE version — <c>TableDefId</c> is derived from the column itself, so the search
/// is also cross-version.
/// </remarks>
[ApiController]
[Route("api/v1/column-defs")]
[Authorize]
public sealed class ColumnDefsController(
    SearchColumnDefsHandler search, ColumnUsageHandler usage) : ControllerBase
{
    /// <summary>Пошук колонок. Право <c>Template.View</c>.</summary>
    /// <param name="q">Підрядок коду чи будь-якого перекладу заголовка; порожній — без фільтра.</param>
    /// <param name="limit">Стеля кількості результатів; <c>0</c> — типове значення.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("search")]
    [ProducesResponseType<IReadOnlyList<ColumnDefSearchResultDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Search(
        [FromQuery] string? q, [FromQuery] int limit, CancellationToken ct)
        => Ok(await search.HandleAsync(q, limit, ct).ConfigureAwait(false));

    /// <summary>Де використовується колонка (ФВ-8.14). Право <c>Template.View</c>.</summary>
    /// <param name="id">Колонка.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/usage")]
    [ProducesResponseType<Ecr.Application.Common.UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Common.UsageResponse>> Usage(
        int id, CancellationToken ct)
        => Ok(await usage.HandleAsync(id, ct).ConfigureAwait(false));
}
