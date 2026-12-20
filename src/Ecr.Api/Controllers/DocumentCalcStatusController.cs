using Ecr.Application.Documents.CalcStatus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>✎ D-577 (L3): document calculation state for the status bar chip.</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentCalcStatusController(GetDocumentCalcStatusHandler status) : ControllerBase
{
    /// <summary>
    /// Document calculation state for a period: stale months (and which of them a recalculation will recalculate), recalculations queued and
    /// running (position, estimated start, "month k of N"), the last current run and the last failure. Permission
    /// <c>Document.View</c> in the document's project; an invisible document — 404.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period on screen (year*100+number).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>resultsStale</c> — only months that can be recalculated (Q3): closed, not yet open, approved months and
    /// an archived project go to <c>staleMonths</c> with <c>recalculable = false</c> and <c>lockedReason</c>. A yearly-layout
    /// document — <c>year</c> is filled, <c>staleMonths</c> — by months of the year. <c>Cache-Control: no-store</c>: the client polls
    /// until <c>activeJobs</c> is empty.
    /// </remarks>
    [HttpGet("{id:long}/calc-status")]
    [ProducesResponseType<DocumentCalcStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(long id, [FromQuery] int periodKey, CancellationToken ct)
    {
        var result = await status.HandleAsync(id, periodKey, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(result);
    }
}
