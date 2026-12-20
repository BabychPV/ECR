using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Collection run log (FR-5.23). Permission <c>Integration.View</c> or <c>Integration.Manage</c>.
/// </summary>
[ApiController]
[Route("api/v1/collection-runs")]
[Authorize]
public sealed class CollectionRunsController(
    ListCollectionRunsHandler list, GetCollectionRunHandler get, ListCoverageEventsHandler events) : ControllerBase
{
    /// <summary>Collection runs, newest first.</summary>
    /// <param name="dataSource">Only runs of this connection's entities.</param>
    /// <param name="entity">Only runs of this collection entity.</param>
    /// <param name="state"><c>Running</c>, <c>Succeeded</c>, <c>Degraded</c>, <c>Failed</c>; anything else — <c>422</c>.</param>
    /// <param name="from">Run start not earlier than (UTC, inclusive).</param>
    /// <param name="to">Run start earlier than (UTC, exclusive).</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">Page size 1..200; <c>0</c> — default 50.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<PagedResult<CollectionRunView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        [FromQuery] int? dataSource,
        [FromQuery] int? entity,
        [FromQuery] string? state,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        CancellationToken ct)
        => Ok(await list
            .HandleAsync(
                new CollectionRunFilter(dataSource, entity, state, ToUtc(from), ToUtc(to)),
                new CursorRequest(limit == 0 ? 50 : limit, cursor),
                ct)
            .ConfigureAwait(false));

    /// <summary>Run with the error text and covered intervals.</summary>
    /// <param name="id">Run identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}")]
    [ProducesResponseType<CollectionRunDetail>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
        => Ok(await get.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Coverage log events: skipping a closed period, conflict with a manual
    /// value, point ceiling (INT-3.3, <c>D-118</c>). Newest first.
    /// </summary>
    /// <remarks>
    /// ⚠ A literal segment, not <c>{id}</c>: the <c>{id:long}</c> constraint in the
    /// run detail keeps these two routes from matching each other.
    /// </remarks>
    /// <param name="dataSource">Only events of this connection's entities.</param>
    /// <param name="entity">Only events of this collection entity.</param>
    /// <param name="status">Any status from <c>CollectionCoverage.KnownStatuses</c> (<c>src/Ecr.Domain/Entities/Integration/IntegrationLogs.cs</c>), case-insensitive: materialization and reference-data sync events; anything else — <c>422</c>.</param>
    /// <param name="periodKey">Only events of this period.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">Page size 1..200; <c>0</c> — default 50.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("coverage-events")]
    [ProducesResponseType<PagedResult<CoverageEventView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CoverageEvents(
        [FromQuery] int? dataSource,
        [FromQuery] int? entity,
        [FromQuery] string? status,
        [FromQuery] int? periodKey,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        CancellationToken ct)
        => Ok(await events
            .HandleAsync(
                new CoverageEventFilter(dataSource, entity, status, periodKey),
                new CursorRequest(limit == 0 ? 50 : limit, cursor),
                ct)
            .ConfigureAwait(false));

    /// <summary>A time without a zone is read as UTC — the same way the log returns it.</summary>
    private static DateTime? ToUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } v => DateTime.SpecifyKind(v, DateTimeKind.Utc),
        { } v => v.ToUniversalTime(),
    };
}
