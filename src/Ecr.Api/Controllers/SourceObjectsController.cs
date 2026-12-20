using Ecr.Application.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-pi-source-wizard (lane 1, AC-0/AC-1): RTQP objects of the source for the "Add PI data" wizard — columns of a view or table
/// function and a preview of the first rows. Read-only (<c>D-44</c>); right <c>Integration.Manage</c>.
/// </summary>
[ApiController]
[Route("api/v1/data-sources/{id:int}/objects")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.DataSource)] // ✎ L-review #1300 MED-4: in the trash — not changed and not run
public sealed class SourceObjectsController(SourceObjectCatalogHandler handler) : ControllerBase
{
    /// <summary>Columns of a view (<c>TemplateView</c>) or table function (<c>TableFunction</c>) with role hints.</summary>
    /// <param name="id">Source.</param>
    /// <param name="kind">Object kind from the catalog.</param>
    /// <param name="name">Object name from the catalog.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("columns")]
    [ProducesResponseType<IReadOnlyList<SourceObjectColumnDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Columns(int id, [FromQuery] string? kind, [FromQuery] string? name, CancellationToken ct)
        => Ok(await handler.ColumnsAsync(id, kind, name, ct).ConfigureAwait(false));

    /// <summary>
    /// First rows of a view (newest first by the Start role column) or of a custom RTQP query; nothing is stored.
    /// </summary>
    /// <param name="id">Source.</param>
    /// <param name="request">View or query, row count, window.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("preview")]
    [ProducesResponseType<SourceObjectPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Preview(int id, [FromBody] SourceObjectPreviewRequest request, CancellationToken ct)
        => Ok(await handler.PreviewAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ all1217-pi-data-flow: full AF hierarchy paths of an element (element names repeat — the path distinguishes them).
    /// </summary>
    /// <param name="id">Source.</param>
    /// <param name="elementId">Element (<c>ID</c> from the catalog, the <c>?element=</c> node).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("element-paths")]
    [ProducesResponseType<SourceElementPathsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ElementPaths(int id, [FromQuery] string? elementId, CancellationToken ct)
        => Ok(await handler.ElementPathsAsync(id, elementId, ct).ConfigureAwait(false));
}
