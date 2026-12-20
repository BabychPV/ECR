using Ecr.Application.Common;
using Ecr.Application.Consistency;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Consistency check findings log and running the check on demand.</summary>
/// <remarks>
/// ⛔ The LOG itself remains read-only, like the audit: a finding is closed by
/// whoever removed the cause, not by whoever looks at it. There is no "acknowledge"
/// action here and there will not be — this is a direct human decision on <c>Q15-03</c>
/// (directive no. 15, decision 2): a finding disappears by itself when the next check
/// passes.
///
/// ⚠ The <c>POST /run</c> action follows from exactly this decision. If a finding
/// cannot be dismissed with a mark, the only way to remove a fixed finding from view is
/// to run the check again; until then it ran only on the nightly schedule, and
/// whoever removed the cause in the morning saw it in the list until the next night.
/// </remarks>
[ApiController]
[Route("api/v1/consistency")]
[Authorize]
public sealed class ConsistencyController(
    GetConsistencyIssuesHandler issues,
    GetConsistencySummaryHandler summary,
    RunConsistencyCheckHandler run) : ControllerBase
{
    /// <summary>
    /// Overall finding counters by severity for the indicators strip.
    /// Permission <c>System.ViewHealth</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Counters are computed over the WHOLE log, not the page: the page
    /// is cursor-based, and a sum over it would lie about the system state. Without the permission —
    /// <c>403</c>, not zeros. Findings are not distinguished by project (the log
    /// is system-level, the permission is administrative), so there are no hidden documents here.
    /// </remarks>
    [HttpGet("summary")]
    [ProducesResponseType<ConsistencySummary>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ConsistencySummary>> Summary(
        [FromQuery] bool openOnly, CancellationToken ct)
        => Ok(await summary.HandleAsync(openOnly, ct).ConfigureAwait(false));

    /// <summary>
    /// Consistency check findings. Permission <c>System.ViewHealth</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Before this endpoint NOBODY read <c>aud.ConsistencyIssue</c> —
    /// neither server nor client. The product showed only the count by type
    /// (the <c>ecr.consistency.issues</c> counter), i.e. "there are 12 findings
    /// <c>BROKEN_FK</c>" with no way to find out where exactly.
    ///
    /// ⚠ Pagination is cursor-based: the table grows with every nightly run, and
    /// the ceiling of one pass is a thousand findings.
    ///
    /// ⚠ <c>message</c> in the response is Ukrainian text written by the
    /// job itself. It is NOT localized: the string catalog exists for API denials
    /// (<c>err.*</c>), not for this log.
    /// </remarks>
    [HttpGet("issues")]
    [ProducesResponseType<ConsistencyIssuePage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]

    // ⚠ `422`, not `400`: a page size outside the limits is a violation of a
    // RULE (`BusinessRuleException` → `ECR-REQ-0422`), not a syntactically
    // invalid request. What the pipeline really returns is declared: verified
    // by the test `Розмір_сторінки_понад_максимум_відхиляється_а_не_обрізається_мовчки`.
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ConsistencyIssuePage>> Issues(
        [FromQuery] string? ruleCode,
        [FromQuery] bool openOnly,
        [FromQuery] int? severity,
        [FromQuery] string? q,
        [FromQuery] int limit,
        [FromQuery] string? cursor,
        CancellationToken ct)
    {
        // ⚠ `limit == 0` means "the client did not name a size" — the default
        // `int` value that comes from a missing parameter. The same shape as in
        // `AuditController`: the limits are checked by the handler, because the rule about page
        // size must hold regardless of where it was called from.
        var page = new CursorRequest(limit == 0 ? 50 : limit, cursor);

        return Ok(await issues
            .HandleAsync(ruleCode, openOnly, severity, q, page, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Running the consistency check on demand. Permission <c>System.RunJob</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>System.RunJob</c> is one of eight permissions that the seed issues and that no
    /// handler checked (<c>BE-28</c>). This is its first caller.
    ///
    /// ⚠ <c>202</c>, not <c>200</c>: the check walks all partitions and cannot
    /// fit into the response. The client reads the state with the same
    /// <c>GET /api/v1/jobs/{jobId}</c> that already shows any progress.
    ///
    /// ⚠ A check that is already queued or already running — <c>409</c>
    /// (<c>ECR-JOB-0409</c>) with its <c>jobId</c>, not a second full walk of the
    /// same tables.
    /// </remarks>
    [HttpPost("run")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Run(
        [FromBody] RunConsistencyCheckRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The permission is checked by the handler (architecture rule 7): it is dangerous,
        // and the decision must be made in the same place where the job is queued.
        var jobId = await run.HandleAsync(request.Reason, ct).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }
}

/// <summary>Request to run the consistency check.</summary>
/// <param name="Reason">
/// Reason; mandatory, goes to the security log (<c>aud.SecurityEvent</c>).
/// </param>
public sealed record RunConsistencyCheckRequest(string Reason);
