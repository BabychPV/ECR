// src/Ecr.Api/Controllers/SourceEventsController.cs
using Ecr.Application.Common;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// Source events (PI Event Frames) → dynamic table rows: template catalog, probe, mapping,
/// events table, "Fetch from PI now" (HSE301 A6, FEATURE-HSE301-VIEW §4.7).
/// </summary>
/// <remarks>
/// ⚠ One controller for the whole family: all actions go to event handlers that share the store
/// <c>ISourceEventMapStore</c>. Rights are checked by the handler (architectural rule 7), not by an attribute.
/// </remarks>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class SourceEventsController(
    ListEventTemplatesHandler templates,
    ProbeSourceEventsHandler probe,
    ListSourceEventsHandler events,
    SyncSourceEventsHandler sync,
    ListSourceEventMapsHandler maps,
    CreateSourceEventMapHandler create,
    UpdateSourceEventMapHandler update,
    DeleteSourceEventMapHandler delete) : ControllerBase
{
    /// <summary>
    /// Catalog of the source's event templates and their attributes. Right <c>Integration.View</c> or <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Data source.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// Writes nothing. Without a configured catalog query — <c>422 ECR-INT-0422</c>
    /// (<c>.eventQueryNotConfigured</c>, <c>.queryKindNotConfigured</c> or <c>.queryKindNotSupported</c>): the "not
    /// configured" state, not an empty list. An unavailable source — <c>503 ECR-INT-0503</c>.
    /// </remarks>
    [HttpGet("data-sources/{id:int}/event-templates")]
    [ProducesResponseType<IReadOnlyList<SourceEventTemplate>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> EventTemplates(int id, CancellationToken ct)
        => Ok(await templates.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Trial read of template events for a window — without writing. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Data source.</param>
    /// <param name="request">Template, window (30 days by default), attributes, event ceiling (20 by default, up to 100).</param>
    /// <param name="ct">Cancellation.</param>
    [RejectTrashedSource(SourceDeletionKind.DataSource)]
    [HttpPost("data-sources/{id:int}/probe-events")]
    [ProducesResponseType<SourceEventProbeResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ProbeEvents(
        int id, [FromBody] SourceEventProbeRequest request, CancellationToken ct)
        => Ok(await probe.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Entity events table: the "event ↔ row" link state, time in the project time zone and UTC, row key, document and
    /// period. Rights — <c>Read</c> on the mapping document; invisible documents do not exist for the user.
    /// </summary>
    /// <param name="id">Event template entity.</param>
    /// <param name="mapId">Only this mapping.</param>
    /// <param name="documentId">Only this document.</param>
    /// <param name="status">Only these states (may repeat); empty — all.</param>
    /// <param name="fromUtc">Event start not earlier than (UTC, inclusive).</param>
    /// <param name="toUtc">Event start earlier than (UTC, exclusive).</param>
    /// <param name="periodKey">Only this period.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">Page size 1..500; <c>0</c> means the default 50.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("sources/{id:int}/source-events")]
    [ProducesResponseType<PagedResult<SourceEventRowDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SourceEvents(
        int id,
        [FromQuery] int? mapId,
        [FromQuery] long? documentId,
        [FromQuery] SourceEventLinkStatus[]? status,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] int? periodKey,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        CancellationToken ct)
        => Ok(await events
            .HandleAsync(
                new SourceEventsFilter(id, mapId, documentId, status, AsUtc(fromUtc), AsUtc(toUtc), periodKey),
                new CursorRequest(limit == 0 ? 50 : limit, cursor),
                ct)
            .ConfigureAwait(false));

    /// <summary>
    /// "Fetch from PI now": queues synchronization of the entity's events. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Event template entity.</param>
    /// <param name="body">
    /// D-464: confirm the mass deletion of events that disappeared in PI, blocked by the "full reconciliation" limit
    /// (<c>max(10, 20 %)</c>, at most 200 per mapping, all rows of the window — always; <c>JobStatus.eventRemovalBlocked</c>
    /// of the previous run). ✎ Audit 31.10 (G3): <c>confirmRemovals</c> — mappings and candidates from
    /// <c>eventRemovalBlocked.perMap</c>, i.e. exactly what the person saw; the job deletes beyond the limit only in them and
    /// only when there are no more candidates. An empty body — an ordinary sync. Same right, the trace is in the structural change log
    /// (<c>SourceEventRemovalConfirmed</c>).
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// A repeated press merges with a job that is already waiting or running (target <c>source-events-e{id}</c>) — the same
    /// job as the scheduled one; a confirmed one has its own target <c>source-events-e{id}-confirm</c>. No active
    /// event mapping — <c>422</c>.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity)]
    [HttpPost("sources/{id:int}/source-events/sync")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Sync(
        int id,
        [FromBody] Contracts.SourceEventSyncBody? body,
        CancellationToken ct)
    {
        // ⚠ 202 with jobId (the ApiConventionTests guard reads exactly the literal in the action body).
        var jobId = await sync.HandleAsync(id, ct, body?.ConfirmRemovals).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>Event mappings; by <paramref name="sourceEntityId"/> — only that entity's. Right <c>Integration.View</c> or <c>Integration.Manage</c>.</summary>
    /// <param name="sourceEntityId">Event template entity; <c>null</c> — all.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("source-event-maps")]
    [ProducesResponseType<IReadOnlyList<SourceEventMapDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListMaps([FromQuery] int? sourceEntityId, CancellationToken ct)
        => Ok(await maps.ListAsync(sourceEntityId, ct).ConfigureAwait(false));

    /// <summary>One event mapping with fields and value correspondences. Right <c>Integration.View</c> or <c>Integration.Manage</c>.</summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("source-event-maps/{id:int}")]
    [ProducesResponseType<SourceEventMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMap(int id, CancellationToken ct)
        => Ok(await maps.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates an event mapping "template → document dynamic table". Right <c>Integration.Manage</c> and the
    /// <c>Manage</c> grant on the document's project.
    /// </summary>
    /// <param name="request">Entity, document, table, volume mode, narrowing, fields.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// Fields must contain <c>$start</c> and <c>$end</c> on Date columns (<c>422 ECR-INT-0422</c>). The trace is in the
    /// structural change log.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("source-event-maps")]
    [ProducesResponseType<SourceEventMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateMap([FromBody] CreateSourceEventMapCommand request, CancellationToken ct)
        => Ok(await create.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Full replacement of mapping settings: volume mode, narrowing, fields, <c>isActive</c> (pause and resume).
    /// Right <c>Integration.Manage</c> and the <c>Manage</c> grant on the document's project.
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="request">New settings.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("source-event-maps/{id:int}")]
    [ProducesResponseType<SourceEventMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateMap(
        int id, [FromBody] UpdateSourceEventMapCommand request, CancellationToken ct)
        => Ok(await update.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Deletes an event mapping for which nothing has been synchronized yet. Right <c>Integration.Manage</c> and the
    /// <c>Manage</c> grant on the document's project.
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// A mapping with "event ↔ row" links — <c>409 ECR-INT-0409</c>: the way out is pause (<c>isActive = false</c>).
    /// </remarks>
    [HttpDelete("source-event-maps/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteMap(int id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    private static DateTime? AsUtc(DateTime? value) => value is { } v
        ? v.Kind switch
        {
            DateTimeKind.Utc => v,
            DateTimeKind.Local => v.ToUniversalTime(),
            _ => DateTime.SpecifyKind(v, DateTimeKind.Utc),
        }
        : null;
}
