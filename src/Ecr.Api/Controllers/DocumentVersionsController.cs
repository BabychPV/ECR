using Ecr.Application.Documents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Document versions (submission slices) and their comparison (FR-5.22).</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentVersionsController(
    ListDocumentVersionsHandler list,
    CompareDocumentVersionsHandler compare) : ControllerBase
{
    /// <summary>Document submission slices for a period, newest first, at most 200. Permission <c>Document.View</c>.</summary>
    [HttpGet("{id:long}/versions")]
    [ProducesResponseType<IReadOnlyList<DocumentVersionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Versions(long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await list.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Difference between version <c>from</c> and version <c>to</c> (or the current state, <c>to=current</c>):
    /// changed cells, added and deleted rows; each list — at most 1000, the rest — <c>truncated</c>.
    /// </summary>
    [HttpGet("{id:long}/compare")]
    [ProducesResponseType<DocumentCompareDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Compare(
        long id, [FromQuery] long from, [FromQuery] string? to, CancellationToken ct)
        => Ok(await compare.HandleAsync(id, from, to, ct).ConfigureAwait(false));
}
