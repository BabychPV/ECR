using Ecr.Application.Common;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Permits (instances of types): list, header, lifecycle <c>Draft → Active → Expired</c>, renewal (Permits, PM-04).
/// Read - <c>Registry.View</c>, write - <c>Registry.EditData</c> (or a resource grant on the type header registry).
/// Permit table rows are read and written through the existing <c>/registries/{PRM_…}/rows?parentEntryId=</c> and
/// <c>entries/batch</c> - there are no dedicated row endpoints.
/// </summary>
[ApiController]
[Route("api/v1/permits")]
[Authorize]
public sealed class PermitsController(
    ListPermitsHandler list,
    GetPermitHandler get,
    CreatePermitHandler create,
    UpdatePermitHandler update,
    DeletePermitHandler delete,
    ActivatePermitHandler activate,
    EndPermitHandler end,
    RenewPermitHandler renew,
    GetPermitUsagesHandler usages) : ControllerBase
{
    /// <summary>List of permits (all accessible types). Right <c>Registry.View</c>.</summary>
    /// <param name="type">Type code.</param>
    /// <param name="status"><c>Draft</c>, <c>Active</c> or <c>Expired</c> as of <paramref name="asOf"/>.</param>
    /// <param name="q">Substring of number, location or type name.</param>
    /// <param name="asOf">Date as of which the state is computed (default today, UTC).</param>
    /// <param name="limit">Page size 1..500 (default 500: the screen computes totals from the full list).</param>
    /// <param name="cursor">Id of the last permit of the previous page.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<PagedResult<PermitListItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        [FromQuery] string? type, [FromQuery] string? status, [FromQuery] string? q, [FromQuery] DateOnly? asOf,
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await list.HandleAsync(new CursorRequest(limit == 0 ? CursorRequest.MaxLimit : limit, cursor), type, status, q, asOf, ct).ConfigureAwait(false));

    /// <summary>Creates a permit as a DRAFT under a published type. Right <c>Registry.EditData</c>.</summary>
    /// <param name="request">Type, number, location, dates.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost]
    [ProducesResponseType<PermitDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreatePermitRequest request, CancellationToken ct)
    {
        var created = await create.HandleAsync(request, ct).ConfigureAwait(false);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    /// <summary>A permit: header, state, tables with totals. Right <c>Registry.View</c>.</summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="asOf">Date as of which the state is computed (default today, UTC).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}")]
    [ProducesResponseType<PermitDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitDto>> Get(long id, [FromQuery] DateOnly? asOf, CancellationToken ct)
        => Ok(await get.HandleAsync(id, asOf, ct).ConfigureAwait(false));

    /// <summary>
    /// "Where used": documents, period, sheet-table-row or header field where the permit is chosen as a value. Right
    /// <c>Registry.View</c>; the response includes only documents of projects the reader can see (<c>Document.View</c>).
    /// </summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="periodKey">Only this period (<c>YYYYNN</c>): period cells and headers of documents with tables in it.</param>
    /// <param name="limit">List size 1..500 (default 200); counters count everything.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/usages")]
    [ProducesResponseType<PermitUsageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitUsageDto>> Usages(
        long id, [FromQuery] int? periodKey, [FromQuery] int? limit, CancellationToken ct)
        => Ok(await usages.HandleAsync(id, periodKey, limit, ct).ConfigureAwait(false));

    /// <summary>
    /// Changes the header of a draft or a current permit (not expired). Right <c>Registry.EditData</c>. The
    /// <c>rowVersion</c> token is from the last read.
    /// </summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="request">New header values and token.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:long}")]
    [ProducesResponseType<PermitDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitDto>> Update(long id, [FromBody] UpdatePermitRequest request, CancellationToken ct)
        => Ok(await update.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Deletes a draft together with the rows of its tables. Right <c>Registry.EditData</c>.</summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Activates a draft (<c>Draft → Active</c>) with an overlap check against current ones. Right <c>Registry.EditData</c>.</summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/activate")]
    [ProducesResponseType<PermitDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitDto>> Activate(long id, CancellationToken ct)
        => Ok(await activate.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Ends a current permit early. Right <c>Registry.EditData</c>.</summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="request">Reason (at least 10 characters) and end date.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/end")]
    [ProducesResponseType<PermitDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitDto>> End(long id, [FromBody] EndPermitRequest request, CancellationToken ct)
        => Ok(await end.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Renews a permit: a new draft with a copy of the header and all rows; start = end of the current one. Right
    /// <c>Registry.EditData</c>. The body is optional.
    /// </summary>
    /// <param name="id">Permit identifier.</param>
    /// <param name="request">Optional end of the new permit.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/renew")]
    [ProducesResponseType<PermitDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Renew(long id, [FromBody] RenewPermitRequest? request, CancellationToken ct)
    {
        var renewed = await renew.HandleAsync(id, request, ct).ConfigureAwait(false);
        return CreatedAtAction(nameof(Get), new { id = renewed.Id }, renewed);
    }
}
