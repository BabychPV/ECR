using Ecr.Application.Documents.Waiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>The values of sources that wait for an approved period, and the decisions about them.</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentWaitingValuesController(LeaveAsApprovedHandler leave, GetWaitingValuesHandler values) : ControllerBase
{
    /// <summary>
    /// The next hundred values of an issue about waiting values: cell, approved value, value of the source and, when the approved ones were
    /// left, who left it and when.
    /// </summary>
    /// <remarks><c>409</c> — the values that wait are others than those the person has seen.</remarks>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period on the screen; of a yearly document any of its year.</param>
    /// <param name="stamp">Stamp of the issue.</param>
    /// <param name="left">The issue is left as approved, or still open.</param>
    /// <param name="skip">How many values the person has already.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/waiting-values")]
    [ProducesResponseType<WaitingValuesPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Values(
        long id, [FromQuery] int periodKey, [FromQuery] string? stamp, [FromQuery] bool left, [FromQuery] int skip, CancellationToken ct)
        => Ok(await values.HandleAsync(id, periodKey, stamp, left, skip, ct).ConfigureAwait(false));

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
