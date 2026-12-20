using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Counters of the background job queue.</summary>
/// <remarks>
/// ⚠ A separate controller on the same <c>api/v1/jobs</c> prefix rather than an action in
/// <see cref="JobsController"/>: that one is created manually in several tests, and
/// each new constructor parameter would break them with no connection to
/// the subject. The literal <c>summary</c> takes precedence over <c>{jobId}</c> - the route
/// <c>GET /jobs/{jobId}</c> does not intercept it (verified by a test).
/// </remarks>
[ApiController]
[Route("api/v1/jobs")]
[Authorize]
public sealed class JobsSummaryController(GetJobsSummaryHandler summary) : ControllerBase
{
    /// <summary>
    /// Queue counters for the metrics strip: running, queued, failures and
    /// successes per day, average start delay. Right <c>System.ViewHealth</c>
    /// - or <c>mine=true</c> for OWN jobs.
    /// </summary>
    /// <param name="mine">Own jobs only; does not require <c>System.ViewHealth</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The same boundary as in the list: without <c>mine</c> and without the right - <c>403</c>,
    /// not zeros; there is no author-identifier parameter. Only numbers are
    /// returned - without failure text and without links to documents.
    /// </remarks>
    [HttpGet("summary")]
    [ProducesResponseType<JobsSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobsSummary>> Summary([FromQuery] bool mine, CancellationToken ct)
        => Ok(await summary.HandleAsync(mine, ct).ConfigureAwait(false));
}
