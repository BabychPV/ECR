using Ecr.Application.Documents.EditAssignments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Document owner (D-443): the owner or project manager transfers ownership to another user who has write
/// permission in the project. The <c>DocumentOwnerTransferred</c> event goes to the security log.
/// </summary>
/// <remarks>
/// ⛔ An invisible document — <c>404</c>, like the rest of the document endpoints; a new owner who cannot be assigned
/// (missing, disabled, without write permission in the project) — one <c>422 documentOwnerInvalid</c> response.
/// </remarks>
[ApiController]
[Route("api/v1/documents/{documentId:long}/owner")]
[Authorize]
public sealed class DocumentOwnerController(TransferDocumentOwnerHandler transfer) : ControllerBase
{
    /// <summary>Transfers document ownership.</summary>
    /// <remarks>
    /// <c>403</c> — the caller is neither the owner nor a project manager; <c>409</c> — the owner was changed concurrently;
    /// <c>422</c> — the new owner cannot be assigned.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<DocumentOwnerDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Transfer(
        long documentId, [FromBody] TransferDocumentOwnerRequest request, CancellationToken ct)
        => Ok(await transfer.HandleAsync(documentId, request, ct).ConfigureAwait(false));
}
