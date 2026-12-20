using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 7, batch 2, P8b, §10.5): "Return from archive" for an archived project and the state of the queued nightly
/// return. The action right is <c>Project.Unarchive</c> (global, automatically granted to nobody — P7) plus <c>Project.Manage</c> with the
/// <c>Manage</c> grant; the state is read by the project manager. ✎ archive-tails: <c>DELETE</c> cancels the queued return.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:int}/unarchive")]
[Authorize]
public sealed class ProjectUnarchiveController(UnarchiveProjectHandler handler) : ControllerBase
{
    /// <summary>Whether a nightly return of the project's year from the archive is queued (<c>pending</c> is <c>null</c>: no).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<UnarchiveStateView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UnarchiveStateView>> Get(int projectId, CancellationToken ct)
        => Ok(await handler.GetStateAsync(projectId, ct).ConfigureAwait(false));

    /// <summary>
    /// Returns the project to work: if the year was not transferred — immediately (<c>state = Active</c>); if transferred — a nightly return of the year
    /// (<c>state = PendingRestore</c>, <c>restoreRequestId</c>). The new window is at least today + 7 days (P9).
    /// </summary>
    /// <remarks>
    /// ⚠ Both results are <c>200</c>: <c>202</c> in this API means a job with a <c>jobId</c>, and a queue request is not a job.
    /// <c>409 ECR-PRD-0409</c>: <c>unarchivePending</c> (already queued), <c>unarchiveNotArchived</c>,
    /// <c>unarchiveInProgress</c>, <c>templateWindowWider</c>; <c>422</c>: <c>unarchiveReasonRequired</c>,
    /// <c>unarchiveWindowTooShort</c>, offset out of range; <c>403</c> — no right, no grant, or not all documents visible.
    /// </remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="request">Reason (mandatory, ≤ 400) and the new own window offset.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost]
    [ProducesResponseType<UnarchiveProjectResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<UnarchiveProjectResult>> Unarchive(
        int projectId, [FromBody] UnarchiveProjectRequest request, CancellationToken ct)
        => Ok(await handler.HandleAsync(projectId, request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ archive-tails: cancels the queued nightly return — the request becomes <c>Cancelled</c>, the project stays in the archive.
    /// </summary>
    /// <remarks>
    /// Rights as in <c>POST</c>. <c>409 ECR-PRD-0409</c>: <c>unarchiveNotPending</c> (nothing queued),
    /// <c>unarchiveCancelTooLate</c> (nightly maintenance has already started); <c>404</c> — the project is invisible.
    /// </remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(int projectId, CancellationToken ct)
    {
        await handler.CancelAsync(projectId, ct).ConfigureAwait(false);
        return NoContent();
    }
}
