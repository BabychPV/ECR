using Ecr.Application.Documents.Waiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Decisions about the values of sources that wait for an approved period.</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentWaitingValuesController(LeaveAsApprovedHandler leave) : ControllerBase
{
    /// <summary>
    /// Leaves the approved values of a sheet and period, or takes that decision back. No value and no state is changed. The right is the
    /// one that reopening the period asks for.
    /// </summary>
    /// <remarks><c>409</c> — the values that wait are others than those the person has seen.</remarks>
    /// <param name="id">Document.</param>
    /// <param name="request">Decision.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/waiting-values/decision")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Decide(long id, [FromBody] LeaveAsApprovedRequest request, CancellationToken ct)
    {
        await leave.HandleAsync(id, request, ct).ConfigureAwait(false);
        return NoContent();
    }
}
