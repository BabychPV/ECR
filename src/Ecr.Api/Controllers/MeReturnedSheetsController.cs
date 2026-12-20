using Ecr.Application.Workflow.ReturnedSheets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ D-449: "Returned for rework" - sheets returned to the current user for rework.</summary>
[ApiController]
[Route("api/v1/me/returned-sheets")]
[Authorize]
public sealed class MeReturnedSheetsController(ListMyReturnedSheetsHandler returned) : ControllerBase
{
    /// <summary>
    /// Sheets returned for rework - rejected by an approver (<c>Rejected</c>) or returned to work
    /// (<c>Draft</c>, last event is <c>Reopen</c>, not by the caller; withdrawal by the author does not count) - that the
    /// current user works on: the document owner, a participant with a grant >= <c>Write</c> on the sheet, or the last submitter with the right
    /// to write to the sheet; the project is not forbidden, the sheet is visible to them. Resubmission removes the sheet from the list.
    /// Oldest returns first; without names of hidden entities.
    /// </summary>
    /// <param name="limit">Page size 1..200 (default 50).</param>
    /// <param name="cursor">Cursor from the previous response.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ReturnedSheetsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(
        [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await returned.HandleAsync(limit, cursor, ct).ConfigureAwait(false));
}
