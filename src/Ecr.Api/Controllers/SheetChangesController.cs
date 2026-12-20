using Ecr.Application.Documents.SheetChanges;
using Ecr.Application.Localization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>Live grid refresh: cheap polling "has anyone changed the sheet data since I read it".</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class SheetChangesController(GetSheetChangesHandler changes) : ControllerBase
{
    /// <summary>
    /// Marker of sheet data changes for a period. Right <c>Document.View</c>; access as for reading the sheet.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period (year*100+number).</param>
    /// <param name="since">Marker of the previous poll; without it — only the current marker (<c>changed = false</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">RS: sheet copy (<c>sheetCopyId</c> from <c>GET …/tables</c>); without it — the original.</param>
    /// <remarks>
    /// <c>changed = true</c> — after <c>since</c> someone else changed the data of the sheet's visible tables; the caller's own writes
    /// only move the marker. A hidden table does not get into <c>changedTables</c>; an invisible document and a
    /// hidden sheet — <c>404 ECR-DOC-0404</c>. A corrupted marker — like the first poll. <c>Cache-Control: no-store</c>.
    /// ✎ LIVE-STATUS: <c>sheetStatus</c>/<c>statusRevision</c> — the sheet approval state; <c>statusChanged</c> — it
    /// changed after <c>since</c> (any transition). The response carries an <c>ETag</c> (everything except the marker); <c>If-None-Match</c>
    /// with a match — <c>304</c> without a body (the sheet state and data are the same for the reader; the marker stays the previous one).
    /// </remarks>
    [HttpGet("{id:long}/sheets/{sheetDefId:int}/changes")]
    [ProducesResponseType<SheetChangesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Changes(
        long id, int sheetDefId, [FromQuery] int periodKey, [FromQuery] string? since, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
    {
        var result = await changes.HandleAsync(id, sheetDefId, periodKey, since, ct, sheetCopyId).ConfigureAwait(false);
        var etag = result.ETag();
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        Response.Headers[HeaderNames.ETag] = etag;
        if (UiStringResolver.IsNotModified(Request.Headers[HeaderNames.IfNoneMatch], etag))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return Ok(result);
    }
}
