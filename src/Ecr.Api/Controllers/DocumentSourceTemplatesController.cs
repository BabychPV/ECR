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
    /// Шаблони, документи яких цей документ читає напряму (<c>DOCVALUE</c> у формулах шаблону чи методологій, що в нього
    /// пишуть), за Id шаблону. Порожньо — документ джерел не читає. Право <c>Document.View</c>; невидимий документ — 404.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/source-templates")]
    [ProducesResponseType<IReadOnlyList<DocumentSourceTemplateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
        => Ok(await sources.HandleAsync(id, ct).ConfigureAwait(false));
}
