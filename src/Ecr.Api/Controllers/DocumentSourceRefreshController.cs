using Ecr.Application.Documents.SourceRefresh;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>The newest values of the sources for one document and month, asked for by a person.</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentSourceRefreshController(RefreshFromSourceHandler refresh) : ControllerBase
{
    /// <summary>Whether the person may ask for the newest values, why not, and when the last ones came.</summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet on the screen.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Copy of the sheet; not given - the original.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Asked when the menu opens, not when the document does.</remarks>
    [HttpGet("{id:long}/source-refresh")]
    [ProducesResponseType<SourceRefreshOptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, [FromQuery] long? sheetCopyId, CancellationToken ct)
    {
        var option = await refresh.GetAsync(id, sheetDefId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(option);
    }

    /// <summary>
    /// Reads the sources of the month again, writes what came into this document and recalculates it. The state of the sheet does not change;
    /// until the end submit and approval are refused with <c>err.ECR-SUB-4221.sourceRefreshPending</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="request">Sheet and month on the screen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Allowed to whoever edits the sheet or decides about it. A second press joins the first one (<c>joined</c>). How far it is:
    /// <c>GET …/calc-status</c>, <c>sourceRefresh</c>.
    /// </remarks>
    [HttpPost("{id:long}/source-refresh")]
    [ProducesResponseType<SourceRefreshStartedDto>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Post(long id, [FromBody] SourceRefreshCommand request, CancellationToken ct)
    {
        var (jobId, joined) = await refresh.HandleAsync(id, request.SheetDefId, request.PeriodKey, request.SheetCopyId, ct).ConfigureAwait(false);
        return Accepted(new SourceRefreshStartedDto(jobId, joined));
    }
}

/// <summary>What the person has on the screen.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
public sealed record SourceRefreshCommand(int SheetDefId, int PeriodKey, long? SheetCopyId = null);
