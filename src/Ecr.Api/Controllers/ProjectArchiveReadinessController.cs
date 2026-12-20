using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 7, §10.1–10.2): readiness of a project year for the archive and the "not submitted" action (taking a sheet off
/// the awaiting list). Right: project management; anyone who cannot see all project documents gets <c>403</c>.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:int}")]
[Authorize]
public sealed class ProjectArchiveReadinessController(ArchiveReadinessHandlers handlers) : ControllerBase
{
    /// <summary>
    /// Year readiness: what blocks the "Archive" button and the automatic mark, unsubmitted and submitted-unapproved sheets,
    /// sheets taken off the awaiting list, active waivers.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("archive-readiness")]
    [ProducesResponseType<ArchiveReadinessView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ArchiveReadinessView>> Get(int projectId, CancellationToken ct)
        => Ok(await handlers.GetAsync(projectId, ct).ConfigureAwait(false));

    /// <summary>
    /// Sheets of one document with months returned for rework (and rejected from them), for the open group of the readiness
    /// panel. A document with none returned gives an empty list.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("archive-readiness/returned/{documentId:long}")]
    [ProducesResponseType<ArchivePendingDocumentSheets>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ArchivePendingDocumentSheets>> GetDocumentSheets(int projectId, long documentId, CancellationToken ct)
        => Ok(await handlers.GetDocumentSheetsAsync(projectId, documentId, ct).ConfigureAwait(false));

    /// <summary>"Not submitted": takes a sheet (or the whole document) off the awaiting list for a period (or the whole year) with a reason.</summary>
    /// <remarks>
    /// <c>409 ECR-PRD-0409</c>: <c>waiverSubmittedOrApproved</c> (the scope includes a submitted or approved one),
    /// <c>waiverExists</c>, <c>projectArchivedWaiver</c>; <c>422</c>: reason empty or too long, period not from the project,
    /// nothing to take off; <c>404</c> — the document (composition row) is not in the project or is invisible.
    /// </remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="request">Target and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("sheet-waivers")]
    [ProducesResponseType<SheetPeriodWaiverView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SheetPeriodWaiverView>> Create(
        int projectId, [FromBody] CreateSheetWaiverRequest request, CancellationToken ct)
    {
        var created = await handlers.CreateAsync(projectId, request, ct).ConfigureAwait(false);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    /// <summary>Cancels a waiver: the sheet is awaited again (an already cancelled one returns <c>204</c> with no change).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="waiverId">Waiver.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("sheet-waivers/{waiverId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Revoke(int projectId, int waiverId, CancellationToken ct)
    {
        await handlers.RevokeAsync(projectId, waiverId, ct).ConfigureAwait(false);
        return NoContent();
    }
}
