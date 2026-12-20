// src/Ecr.Api/Controllers/ColumnDefsController.cs
using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Search for columns by name or code, across all template versions
/// (directive "search for a column by name instead of a bare ColumnDefId").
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
    /// <summary>Column search. Permission <c>Template.View</c>.</summary>
    /// <param name="q">Substring of the code or of any header translation; empty — no filter.</param>
    /// <param name="limit">Ceiling on the number of results; <c>0</c> — default value.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("search")]
    [ProducesResponseType<IReadOnlyList<ColumnDefSearchResultDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Search(
        [FromQuery] string? q, [FromQuery] int limit, CancellationToken ct)
        => Ok(await search.HandleAsync(q, limit, ct).ConfigureAwait(false));

    /// <summary>Where a column is used (FR-8.14). Permission <c>Template.View</c>.</summary>
    /// <param name="id">Column.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/usage")]
    [ProducesResponseType<Ecr.Application.Common.UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Common.UsageResponse>> Usage(
        int id, CancellationToken ct)
        => Ok(await usage.HandleAsync(id, ct).ConfigureAwait(false));
}
