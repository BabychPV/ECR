using Ecr.Application.Documents.Sources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ no-hardcode-templates PR9d: source templates of a document (from the DOCVALUE edges of the dependency graph).</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentSourceTemplatesController(GetDocumentSourceTemplatesHandler sources) : ControllerBase
{
    /// <summary>
    /// Templates whose documents this document reads directly (<c>DOCVALUE</c> in formulas of the template or of methodologies that write
    /// into it), by template Id. Empty — the document reads no sources. Permission <c>Document.View</c>; an invisible document — 404.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/source-templates")]
    [ProducesResponseType<IReadOnlyList<DocumentSourceTemplateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
        => Ok(await sources.HandleAsync(id, ct).ConfigureAwait(false));
}
