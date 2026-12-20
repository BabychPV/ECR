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
    /// Попередній перегляд видалення документа З ДАНИМИ — кількості комірок, результатів, прогонів, проблем, погоджень,
    /// повідомлень чату, місяці; заархівовані періоди (B69), мапи подій джерела і документи, що читають цей (B80), — тоді
    /// <c>blocker</c> називає причину. Право <c>Project.DeleteWithData</c> (глобальне, лише SystemAdministrator).
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/deletion-preview")]
    [ProducesResponseType<DocumentPurgePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DocumentPurgePreviewDto>> DeletionPreview(long id, CancellationToken ct)
        => Ok(await purge.PreviewAsync(id, ct).ConfigureAwait(false));

    /// <summary>Видаляє документ будь-якого стану з УСІМА даними — незворотно. Право <c>Project.DeleteWithData</c>.</summary>
    /// <remarks>
    /// Тіло — набраний ключ документа (точний збіг) і обов'язкова причина (<c>422 ECR-DOC-0422</c>: <c>purgeCodeMismatch</c>,
    /// <c>purgeReasonRequired</c>). Відмова <c>409 ECR-DOC-0409</c>: <c>purgeArchived</c> (B69), <c>purgeHasEventMap</c>,
    /// <c>purgeHasDependants</c> (B80). Одна транзакція; подія журналу безпеки <c>DocumentDeletedWithData</c> з причиною й
    /// підсумком. Проєкт і сусідні документи лишаються.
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
