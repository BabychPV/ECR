using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// A closed month opened for ONE document only (acceptance 08.11 (i); human's words 08.11: "what if I need
/// to open it for only one document?").
/// </summary>
/// <remarks>
/// ⚠ The period stays closed: the other documents of the month are not editable. Permission — <c>Period.Reopen</c> in the
/// document's project; a reason is mandatory and goes to the log; the term expires by itself, and <c>PeriodStateJob</c> marks the exception
/// closed (≤ 10 min) and also writes to the log.
/// </remarks>
[ApiController]
[Route("api/v1/documents/{documentId:long}/period-reopen")]
[Authorize]
public sealed class DocumentPeriodReopensController(
    GetDocumentPeriodReopenHandler get,
    OpenDocumentPeriodReopenHandler open,
    CloseDocumentPeriodReopenHandler close) : ControllerBase
{
    /// <summary>
    /// Month state for a document: the active exception (if any), whether the current user can open the month and why not,
    /// the default term (end of the site's day).
    /// </summary>
    [HttpGet]
    [ProducesResponseType<DocumentPeriodReopenState>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DocumentPeriodReopenState>> Get(
        long documentId, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await get.HandleAsync(documentId, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Opens a closed month for this document only until <c>openUntil</c> (<c>null</c> — end of the site's day).
    /// An active exception is replaced by the new term and reason.
    /// </summary>
    /// <remarks>
    /// <c>403</c> — no <c>Period.Reopen</c> permission in the project; <c>404</c> — the document is invisible or there is no month;
    /// <c>409 ECR-PRD-0409</c> — the month is not closed or the project is archived; <c>422 ECR-PRD-0422</c> — the reason is empty
    /// or too long, the term is not in the future.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<DocumentPeriodReopenView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DocumentPeriodReopenView>> Open(
        long documentId, [FromBody] OpenDocumentPeriodReopenRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await open
            .HandleAsync(documentId, request.PeriodKey, request.Reason, request.OpenUntil, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Closes an active exception before its term ("Close now" on the Periods tab, acceptance i4): the month is closed again for
    /// this document too. Nothing open — does nothing.
    /// </summary>
    /// <remarks>
    /// <c>403</c> — no <c>Period.Reopen</c> permission in the project; <c>404</c> — the document is invisible. The log
    /// <c>DocumentPeriodReopen/Close</c>.
    /// </remarks>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Close(long documentId, [FromQuery] int periodKey, CancellationToken ct)
    {
        await close.HandleAsync(documentId, periodKey, ct).ConfigureAwait(false);

        return NoContent();
    }
}

/// <summary>Request to open a closed month for a document.</summary>
/// <param name="PeriodKey">Month (YYYYMM).</param>
/// <param name="Reason">Reason; mandatory, goes to the log.</param>
/// <param name="OpenUntil">Until when (UTC); <c>null</c> — until the end of the site's day. There is no open-ended option.</param>
public sealed record OpenDocumentPeriodReopenRequest(int PeriodKey, string Reason, DateTime? OpenUntil);
