using Ecr.Application.Common;
using Ecr.Application.Integration.RawData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// "Where does this value come from" (<c>D-463</c>): the PI source of a document cell. Permission <c>Document.View</c> in the document's
/// project — access to exactly this cell (document visibility, Deny, column, Q-17).
/// </summary>
/// <remarks>
/// ⛔ An invisible cell (document, instance, table, column, row, someone else's mapping) — the same
/// <c>404 err.ECR-DOC-0404.document</c> as in the table slice. A visible cell without a mapping — <c>200</c> with
/// empty <c>sources</c>: the person sees the cell, there is nothing to hide.
/// </remarks>
[ApiController]
[Route("api/v1/documents/{documentId:long}/tables/{tableInstanceId:long}/cell-source")]
[Authorize]
public sealed class CellSourceController(CellSourceHandler cellSource) : ControllerBase
{
    /// <summary>Mappings feeding the cell: tag, aggregation, units, period window, last collection, coverage events.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Document table instance.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="columnDefId">Column (<c>ColumnDto.id</c> of the slice).</param>
    /// <param name="from">
    /// ✎ D-603: start of an arbitrary point range (UTC) — only with <c>Integration.View</c>/<c>Integration.Manage</c>;
    /// without the permission — <c>404</c>, like an invisible cell. Together with <paramref name="to"/>, no longer than 366 days.
    /// </param>
    /// <param name="to">✎ D-603: end of the range (UTC, exclusive).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<CellSourceView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Summary(
        long documentId,
        long tableInstanceId,
        [FromQuery] string? rowKey,
        [FromQuery] int columnDefId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        CancellationToken ct)
        => Ok(await cellSource.SummaryAsync(documentId, tableInstanceId, rowKey, columnDefId, from, to, ct).ConfigureAwait(false));

    /// <summary>Page of raw points of the mapping tag over the cell's period, newest first.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="columnDefId">Column.</param>
    /// <param name="mapId">Mapping from <c>sources[].mapId</c>; someone else's — <c>404</c>.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">Page size 1..500; <c>0</c> — 100.</param>
    /// <param name="from">✎ D-603: start of an arbitrary range (UTC) — only with the integration permission.</param>
    /// <param name="to">✎ D-603: end of the range (UTC, exclusive).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("points")]
    [ProducesResponseType<PagedResult<RawPointView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Points(
        long documentId,
        long tableInstanceId,
        [FromQuery] string? rowKey,
        [FromQuery] int columnDefId,
        [FromQuery] int mapId,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        CancellationToken ct)
        => Ok(await cellSource
            .PointsAsync(documentId, tableInstanceId, rowKey, columnDefId, mapId, cursor, limit, from, to, ct)
            .ConfigureAwait(false));

    /// <summary>Aggregated series of the mapping tag over the cell's period (≤ <paramref name="buckets"/> buckets).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="columnDefId">Column.</param>
    /// <param name="mapId">Mapping from <c>sources[].mapId</c>.</param>
    /// <param name="buckets">Number of buckets 1..2000; <c>0</c> — 500.</param>
    /// <param name="from">✎ D-603: start of an arbitrary range (UTC) — only with the integration permission.</param>
    /// <param name="to">✎ D-603: end of the range (UTC, exclusive).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("series")]
    [ProducesResponseType<RawSeriesView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Series(
        long documentId,
        long tableInstanceId,
        [FromQuery] string? rowKey,
        [FromQuery] int columnDefId,
        [FromQuery] int mapId,
        [FromQuery] int buckets,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        CancellationToken ct)
        => Ok(await cellSource
            .SeriesAsync(documentId, tableInstanceId, rowKey, columnDefId, mapId, buckets, from, to, ct)
            .ConfigureAwait(false));
}
