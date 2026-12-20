using Ecr.Application.Workflow.ApprovalQueue;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>"For approval": sheets awaiting a decision by the current user (FR-12.5).</summary>
[ApiController]
[Route("api/v1/me/approval-queue")]
[Authorize]
public sealed class MeApprovalQueueController(ListMyApprovalQueueHandler queue) : ControllerBase
{
    /// <summary>
    /// Submitted sheets the current user can approve right now: the document and sheet are visible to them, the step
    /// of the approval route is their role, the grant level is at least <c>Approve</c>, and they are not the submitter.
    /// Oldest submissions first; without names of hidden entities.
    /// </summary>
    /// <param name="limit">Page size 1..200 (default 50).</param>
    /// <param name="cursor">Cursor from the previous response.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ApprovalQueueDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(
        [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await queue.HandleAsync(limit, cursor, ct).ConfigureAwait(false));
}
