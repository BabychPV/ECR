using Ecr.Application.Documents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ 29.11 (document-purge): deleting a document of any state WITH DATA — a mirror of
/// <c>ProjectsController.DeletionPreview</c>/<c>Purge</c> for a single document. A separate controller, not two more constructor
/// parameters of <see cref="DocumentsController"/>: a rare administrative action, its own handler.
/// </summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentPurgeController(PurgeDocumentHandler purge) : ControllerBase
{
    /// <summary>
    /// Preview of deleting a document WITH DATA — counts of cells, results, runs, issues, approvals,
    /// chat messages, months; archived periods (B69), source event maps and documents that read this one (B80) — then
    /// <c>blocker</c> names the reason. Permission <c>Project.DeleteWithData</c> (global, SystemAdministrator only).
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/deletion-preview")]
    [ProducesResponseType<DocumentPurgePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DocumentPurgePreviewDto>> DeletionPreview(long id, CancellationToken ct)
        => Ok(await purge.PreviewAsync(id, ct).ConfigureAwait(false));

    /// <summary>Deletes a document of any state with ALL its data — irreversibly. Permission <c>Project.DeleteWithData</c>.</summary>
    /// <remarks>
    /// The body — the typed document key (exact match) and a mandatory reason (<c>422 ECR-DOC-0422</c>: <c>purgeCodeMismatch</c>,
    /// <c>purgeReasonRequired</c>). Denial <c>409 ECR-DOC-0409</c>: <c>purgeArchived</c> (B69), <c>purgeHasEventMap</c>,
    /// <c>purgeHasDependants</c> (B80). One transaction; security log event <c>DocumentDeletedWithData</c> with the reason and
    /// summary. The project and neighboring documents remain.
    /// </remarks>
    /// <param name="id">Document.</param>
    /// <param name="request">Key and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/purge")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Purge(long id, [FromBody] PurgeDocumentRequest request, CancellationToken ct)
    {
        await purge.HandleAsync(id, request, ct).ConfigureAwait(false);

        return NoContent();
    }
}
