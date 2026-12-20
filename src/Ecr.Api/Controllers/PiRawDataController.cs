using Ecr.Application.Common;
using Ecr.Application.Integration.RawData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// "PI data" (<c>D-463</c>): already collected points of a collection entity (<c>ext.RawDataPoint</c>).
/// Right <c>Integration.View</c> or <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⚠ Read-only of collected data: this controller does not go to the live source and writes nothing (PI AF is
/// strictly a source, <c>D-44</c>), except a security event about the export.
/// </remarks>
[ApiController]
[Route("api/v1/sources/{id:int}/raw-data")]
[Authorize]
public sealed class PiRawDataController(RawDataHandler rawData, IConfiguration configuration) : ControllerBase
{
    /// <summary>An entity and its tags (mapping fields; without mappings - the entity's own path).</summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("tags")]
    [ProducesResponseType<RawDataTagsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Tags(int id, CancellationToken ct)
        => Ok(await rawData.TagsAsync(id, ct).ConfigureAwait(false));

    /// <summary>A page of tag points, newest first (cursor by timestamp).</summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="path">Tag - attribute path in the source (1..400 characters, verbatim).</param>
    /// <param name="fromUtc">Window start (UTC, inclusive); <c>null</c> - 7 days before the end.</param>
    /// <param name="toUtc">Window end (UTC, exclusive); <c>null</c> - "now". Window ≤ 400 days.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">Page size 1..500; <c>0</c> - 100.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("points")]
    [ProducesResponseType<PagedResult<RawPointView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Points(
        int id,
        [FromQuery] string? path,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        CancellationToken ct)
        => Ok(await rawData.PointsAsync(id, path, fromUtc, toUtc, cursor, limit, ct).ConfigureAwait(false));

    /// <summary>
    /// Collapsed tag series for a chart: ≤ <paramref name="buckets"/> buckets (count, min, max, average)
    /// over the whole window - the response size does not depend on the number of points.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="path">Tag.</param>
    /// <param name="fromUtc">Window start.</param>
    /// <param name="toUtc">Window end (≤ 400 days from the start).</param>
    /// <param name="buckets">Number of buckets 1..2000; <c>0</c> - 500.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("series")]
    [ProducesResponseType<RawSeriesView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Series(
        int id,
        [FromQuery] string? path,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] int buckets,
        CancellationToken ct)
        => Ok(await rawData.SeriesAsync(id, path, fromUtc, toUtc, buckets, ct).ConfigureAwait(false));

    /// <summary>Collection coverage of the window: merged collected intervals, gaps, last run and last success.</summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="fromUtc">Window start.</param>
    /// <param name="toUtc">Window end (≤ 400 days from the start).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("coverage")]
    [ProducesResponseType<RawCoverageView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Coverage(
        int id, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct)
        => Ok(await rawData.CoverageAsync(id, fromUtc, toUtc, ct).ConfigureAwait(false));

    /// <summary>Tag points as a streamed CSV, in ascending time order.</summary>
    /// <remarks>
    /// Ceiling <c>Integration:RawDataExportMaxRows</c> (default 100,000); above it - <c>422 auditExportTooLarge</c>
    /// before the first byte. UTF-8 with BOM; time - UTC ISO 8601; text values starting with <c>= + - @</c>
    /// are neutralized. The export is recorded as the security event <c>PiRawDataExported</c> (without values).
    /// </remarks>
    /// <param name="id">Collection entity.</param>
    /// <param name="path">Tag.</param>
    /// <param name="fromUtc">Window start.</param>
    /// <param name="toUtc">Window end (≤ 400 days from the start).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Export(
        int id,
        [FromQuery] string? path,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        CancellationToken ct)
    {
        var maxRows = configuration.GetValue("Integration:RawDataExportMaxRows", RawDataHandler.RawExportMaxRowsDefault);

        // All refusals (403/404/422) - here, before the first byte of the response.
        var export = await rawData.PrepareExportAsync(id, path, fromUtc, toUtc, maxRows, ct).ConfigureAwait(false);

        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileName = export.FileName,
        }.ToString();

        await using var writer = new StreamWriter(Response.Body, new System.Text.UTF8Encoding(true), 64 * 1024);
        await writer.WriteAsync(CsvFormat.Row(RawDataQuery.CsvColumns)).ConfigureAwait(false);

        await foreach (var row in export.Rows.WithCancellation(ct).ConfigureAwait(false))
        {
            await writer.WriteAsync(RawDataQuery.ToCsv(row)).ConfigureAwait(false);
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);
        return new EmptyResult();
    }
}
