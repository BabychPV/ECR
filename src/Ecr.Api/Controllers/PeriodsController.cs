using Ecr.Application.Periods;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Operations on a period.</summary>
[ApiController]
[Route("api/v1/periods")]
[Authorize]
public sealed class PeriodsController(ReopenPeriodHandler reopen) : ControllerBase
{
    /// <summary>
    /// Reopens a closed period. Right <c>Period.Reopen</c>.
    /// </summary>
    /// <remarks>
    /// Reopening a period and reopening a document are <b>different</b> operations with
    /// different rights (<c>D-67</c>). A reason is required: a closed period
    /// is a submitted reporting state, and changing it must be explained in the audit.
    /// <para>
    /// ⚠ This is the <b>only</b> manual change of period state (human decision
    /// <c>Q15-02</c>, directive no. 15 <c>BE-29</c>). <c>Open</c>, <c>Close</c> and
    /// <c>Archive</c> remain with <c>PeriodStateJob</c> - period state has
    /// one calendar, not two sources.
    /// </para>
    /// <para>
    /// ⛔ Reopening a period that is not closed - <c>409 ECR-PRD-0409</c>, a reason made of
    /// only whitespace - <c>422 ECR-PRD-0422</c>. Both refusals are decided by the domain
    /// (<c>Period.Reopen</c>), not by this controller.
    /// </para>
    /// </remarks>
    [HttpPost("{id:int}/reopen")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Reopen(
        int id, [FromBody] ReopenPeriodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The Period.Reopen right is checked by the handler: it is dangerous, and the decision
        // must be made in the same place where the action is performed.
        await reopen.HandleAsync(id, request.Reason, request.Until, ct).ConfigureAwait(false);
        return NoContent();
    }
}

/// <summary>Request to reopen a period.</summary>
/// <param name="Reason">Reason; required, goes into the audit.</param>
/// <param name="Until">
/// Until when the period stays open; <c>null</c> - until the end of
/// the current day in the site's time zone.
/// </param>
/// <remarks>
/// ⛔ <c>null</c> is NOT "indefinitely", although that very word stood here.
/// <c>ReopenPeriodHandler</c> substitutes the end of the site day
/// (<c>EndOfSiteDay</c>, <c>D-68</c>), and an indefinite reopening does not exist
/// at all: <c>PeriodStateJob</c> returns the period to <c>Closed</c> as soon as
/// <c>ReopenedUntil</c> passes. A description promising otherwise reaches the client
/// in <c>openapi.snapshot.json</c> and <c>schema.d.ts</c> - i.e. it misleads
/// exactly the person building the button.
/// </remarks>
public sealed record ReopenPeriodRequest(string Reason, DateTime? Until);
