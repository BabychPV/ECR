using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>State of background jobs.</summary>
[ApiController]
[Route("api/v1/jobs")]
[Authorize]
public sealed class JobsController(
    GetJobStatusHandler status,
    ListJobsHandler list,
    RestartJobHandler restart,
    CancelJobHandler cancel) : ControllerBase
{
    /// <summary>
    /// Latest background jobs. Right <c>System.ViewHealth</c> - or
    /// <c>mine=true</c> for OWN jobs (BE-08).
    /// </summary>
    /// <param name="state">
    /// Job state: <c>Queued</c>, <c>Running</c>, <c>Succeeded</c>,
    /// <c>Failed</c>, <c>Cancelled</c>. Unknown - <c>422</c>, not an empty
    /// list.
    /// </param>
    /// <param name="code">Job code (type), as in <c>JobSummary.jobCode</c>.</param>
    /// <param name="mine">Own jobs only; does not require <c>System.ViewHealth</c>.</param>
    /// <param name="limit">How many to return, 1…50.</param>
    /// <param name="hideRoutine">Without successful formula recalculations - for the "My tasks" drawer.</param>
    /// <param name="projectId">
    /// Only jobs of the project: document jobs - of its documents, as well as recalculations of the whole project.
    /// </param>
    /// <param name="parentJobId">Only child jobs of this schedule (project recalculation -> documents).</param>
    /// <param name="hideChildren">Without child jobs of the schedule - a project recalculation as a single row.</param>
    /// <param name="kind">
    /// Job kind: <c>projectRecalculation</c> or <c>documentRecalculation</c>. Unknown - <c>422</c>.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Without this endpoint a job failure was visible only to someone who already knows
    /// its GUID: the list is the only way to find out WHAT failed, rather than merely
    /// check what one has already guessed (`FV-12.4`).
    /// <para>
    /// ⛔ <b>The job's author CANNOT be named from the request.</b> The action does not have and
    /// will not have a user-identifier parameter: <c>mine=true</c> is
    /// an access boundary (own jobs are visible without <c>System.ViewHealth</c>, Q-156),
    /// and a "whose jobs" parameter would turn this exemption into a way to read
    /// someone else's queue. The owner is taken only from <c>ICurrentUser</c> in the handler.
    /// </para>
    /// <para>
    /// ⛔ Without <c>mine</c> and without the right - <c>403</c>, not an empty list:
    /// "there are no jobs" and "they are not shown to you" are different responses, and the first
    /// would be untrue here.
    /// </para>
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<JobSummary>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<JobSummary>>> List(
        [FromQuery] string? state,
        [FromQuery] string? code,
        [FromQuery] bool mine,
        [FromQuery] int? limit,
        [FromQuery] bool hideRoutine,
        [FromQuery] int? projectId,
        [FromQuery] string? parentJobId,
        [FromQuery] bool hideChildren,
        [FromQuery] string? kind,
        CancellationToken ct)
        => Ok(await list
            .HandleAsync(
                state, code, mine, limit, hideRoutine,
                new JobListScope(projectId, parentJobId, hideChildren, kind), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Job state by its identifier. Right <c>System.ViewHealth</c>.
    /// </summary>
    /// <remarks>
    /// Anything longer than ~5 s goes to the background and returns <c>jobId</c>; the UI shows progress
    /// through this endpoint. A job that does not exist is a 404, not an empty
    /// state: otherwise the client would poll a non-existent identifier forever.
    /// </remarks>
    [HttpGet("{jobId}")]
    [ProducesResponseType<JobStatus>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<JobStatus>> Get(string jobId, CancellationToken ct)
    {
        var found = await status.HandleAsync(jobId, ct).ConfigureAwait(false);

        return found is null ? NotFound() : Ok(found);
    }

    /// <summary>
    /// Manual restart of a failed job. Someone else's or a system job - right <c>System.RunJob</c>
    /// (S-2, D-496); one's own - the author (directive no. 11, T10 #40; UX-09).
    /// </summary>
    /// <remarks>
    /// ⚠ The same <c>jobId</c> is "queued" again - not a new identifier:
    /// a client already showing this job keeps polling the same
    /// <c>GET /jobs/{jobId}</c>.
    /// </remarks>
    [HttpPost("{jobId}/restart")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Restart(string jobId, CancellationToken ct)
    {
        await restart.HandleAsync(jobId, ct).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>
    /// Asks a job to finish. Someone else's or a system job - right <c>System.RunJob</c>
    /// (S-2, D-496); one's own - the author without the right (Q-156).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>202</c>, not <c>204</c>: cancellation is a request, not a kill.
    /// The job sees the token and ends with state <c>Cancelled</c> at the nearest
    /// batch boundary, so at the moment of the response it is STILL RUNNING. The client reads
    /// the state with the same <c>GET /jobs/{jobId}</c> with which it already shows progress.
    /// <para>
    /// ⛔ Before this route there was nothing to stop a twenty-minute recalculation from the UI:
    /// <c>CancelAsync</c> was called only by eviction from the inside
    /// (<c>D2-64</c>).
    /// </para>
    /// <para>
    /// ⚠ <c>jobId</c> contains <c>#</c> (<c>IRecalculationJob#42</c>), and in a
    /// URL that starts a fragment - the client must encode the segment
    /// (<c>encodeURIComponent</c>). This is exactly what broke step 17 of <c>smoke.ps1</c>.
    /// </para>
    /// </remarks>
    [HttpPost("{jobId}/cancel")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(string jobId, CancellationToken ct)
    {
        await cancel.HandleAsync(jobId, ct).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }
}
