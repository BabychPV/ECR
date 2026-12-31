using Ecr.Application.Catalogue;
using Ecr.Application.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>F400: one catalogue of what the system has, for the script editor and the dataset editor. Descriptions only, never values.</summary>
[ApiController]
[Route("api/v1/catalogue")]
[Authorize]
public sealed class SystemCatalogueController(SystemCatalogueHandler catalogue) : ControllerBase
{
    /// <summary>
    /// Tables of templates, registries, permits and their tables, gas composition, PI calculations, results of methodologies, page by page, by
    /// address. Rights: <c>Calculation.View</c> or <c>ReportDataset.View</c>; what the caller may not see is only counted.
    /// </summary>
    /// <param name="text">Part of a code or of a name in any language, 200 characters at most.</param>
    /// <param name="kind"><c>table</c>, <c>registry</c>, <c>permit</c>, <c>permitTable</c>, <c>gas</c>, <c>pi</c> or <c>result</c>; empty - all.</param>
    /// <param name="cursor"><c>nextCursor</c> of the page before.</param>
    /// <param name="limit">Things on the page, 1..500 (50 by default).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<CataloguePageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CataloguePageDto>> Find(
        [FromQuery] string? text, [FromQuery] string? kind, [FromQuery] string? cursor, [FromQuery] int limit, CancellationToken ct)
        => Ok(await catalogue.FindAsync(text, kind, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct).ConfigureAwait(false));

    /// <summary>
    /// Fields and links of 1 to 50 things, in the order asked. An address that has nothing, or nothing the caller may see, comes back with
    /// <c>found = false</c>. Changes nothing. Rights as for the list.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="request">Addresses, 1 to 50.</param>
    [HttpPost("describe")]
    [ProducesResponseType<IReadOnlyList<CatalogueDescriptionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<CatalogueDescriptionDto>>> Describe([FromBody] DescribeCatalogueRequest request, CancellationToken ct)
        => Ok(await catalogue.DescribeAsync(request.Addresses, ct).ConfigureAwait(false));
}
