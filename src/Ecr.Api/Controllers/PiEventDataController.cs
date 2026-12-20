using Ecr.Application.Common;
using Ecr.Application.Integration.RawData;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// "PI data" for PI events (Event Frames, <c>D-465</c>): mappings of the template entity, events by window with attribute values
/// from the sync's last read and comparison with cells, deletion journal, CSV.
/// Right <c>Integration.View</c> or <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⚠ Storage only: the controller does not go to live PI and writes nothing except a security event about the export. For a document the
/// reader cannot see - no row key, document or cell values.
/// </remarks>
[ApiController]
[Route("api/v1/sources/{id:int}/raw-data/events")]
[Authorize]
public sealed class PiEventDataController(PiEventDataHandler events, IConfiguration configuration) : ControllerBase
{
    /// <summary>Event mappings of the entity and periods intersecting the window.</summary>
    /// <param name="id">Event template entity.</param>
    /// <param name="fromUtc">Window start (UTC); <c>null</c> - 7 days before the end.</param>
    /// <param name="toUtc">Window end (UTC, exclusive); <c>null</c> - "now". Window ≤ 400 days.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("maps")]
    [ProducesResponseType<PiEventMapsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Maps(int id, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct)
        => Ok(await events.MapsAsync(id, fromUtc, toUtc, ct).ConfigureAwait(false));

    /// <summary>A page of mapping events by start window, newest first (cursor by start and Id).</summary>
    /// <param name="id">Event template entity.</param>
    /// <param name="mapId">Mapping; <c>null</c> - the entity's first mapping.</param>
    /// <param name="fromUtc">Window start (UTC, inclusive).</param>
    /// <param name="toUtc">Window end (UTC, exclusive); ≤ 400 days from the start.</param>
    /// <param name="status">Link states; empty - all.</param>
    /// <param name="element">Primary element starts with (case-insensitive).</param>
    /// <param name="name">Event name contains.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">1..200; <c>0</c> — 50.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<PagedResult<PiEventView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        int id,
        [FromQuery] int? mapId,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] SourceEventLinkStatus[]? status,
        [FromQuery] string? element,
        [FromQuery] string? name,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        CancellationToken ct)
        => Ok(await events.EventsAsync(id, mapId, fromUtc, toUtc, status, element, name, cursor, limit, ct).ConfigureAwait(false));

    /// <summary>Journal of event-row deletions of the entity (full reconciliation) by deletion-time window, newest first.</summary>
    /// <param name="id">Event template entity.</param>
    /// <param name="fromUtc">Window start.</param>
    /// <param name="toUtc">Window end (≤ 400 days).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("removed")]
    [ProducesResponseType<PiEventRemovalsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Removed(int id, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct)
        => Ok(await events.RemovalsAsync(id, fromUtc, toUtc, ct).ConfigureAwait(false));

    /// <summary>Mapping events x fields as a streamed CSV.</summary>
    /// <remarks>
    /// Ceiling <c>Integration:RawDataExportMaxRows</c> (default 100,000 "event x field" rows); above it -
    /// <c>422 auditExportTooLarge</c> before the first byte. UTF-8 with BOM; time - UTC ISO 8601; source and cell text
    /// is neutralized against formulas. Security event <c>PiEventDataExported</c> (without values). Cells of a document the
    /// reader cannot see are empty.
    /// </remarks>
    /// <param name="id">Event template entity.</param>
    /// <param name="mapId">Mapping; <c>null</c> - the first.</param>
    /// <param name="fromUtc">Window start.</param>
    /// <param name="toUtc">Window end (≤ 400 days).</param>
    /// <param name="status">Link states.</param>
    /// <param name="element">Primary element starts with.</param>
    /// <param name="name">Name contains.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Export(
        int id,
        [FromQuery] int? mapId,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] SourceEventLinkStatus[]? status,
        [FromQuery] string? element,
        [FromQuery] string? name,
        CancellationToken ct)
    {
        var maxRows = configuration.GetValue("Integration:RawDataExportMaxRows", RawDataHandler.RawExportMaxRowsDefault);

        // All refusals (403/404/422) - here, before the first byte of the response.
        var export = await events
            .PrepareExportAsync(id, mapId, fromUtc, toUtc, status, element, name, maxRows, ct)
            .ConfigureAwait(false);

        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileName = export.FileName,
        }.ToString();

        await using var writer = new StreamWriter(Response.Body, new System.Text.UTF8Encoding(true), 64 * 1024);
        await writer.WriteAsync(CsvFormat.Row(PiEventDataHandler.CsvColumns)).ConfigureAwait(false);

        await foreach (var row in export.Rows.WithCancellation(ct).ConfigureAwait(false))
        {
            await writer.WriteAsync(PiEventDataHandler.ToCsv(row)).ConfigureAwait(false);
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);
        return new EmptyResult();
    }
}
