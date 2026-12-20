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
    /// Маркер змін даних аркуша за період. Право <c>Document.View</c>; доступ — як на читання аркуша.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period (year*100+number).</param>
    /// <param name="since">Marker of the previous poll; without it — only the current marker (<c>changed = false</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">RS: sheet copy (<c>sheetCopyId</c> from <c>GET …/tables</c>); without it — the original.</param>
    /// <remarks>
    /// <c>changed = true</c> — після <c>since</c> дані видимих таблиць аркуша змінив хтось інший; власні записи
    /// викликача лише пересувають маркер. Схована таблиця не потрапляє в <c>changedTables</c>; невидимий документ і
    /// схований аркуш — <c>404 ECR-DOC-0404</c>. Зіпсований маркер — як перше опитування. <c>Cache-Control: no-store</c>.
    /// ✎ LIVE-STATUS: <c>sheetStatus</c>/<c>statusRevision</c> — стан погодження аркуша; <c>statusChanged</c> — він
    /// змінився після <c>since</c> (будь-який перехід). Відповідь несе <c>ETag</c> (усе, крім маркера); <c>If-None-Match</c>
    /// зі збігом — <c>304</c> без тіла (стан і дані аркуша для читача ті самі; маркер лишається попередній).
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
