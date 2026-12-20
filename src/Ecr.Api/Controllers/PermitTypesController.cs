using Ecr.Application.Common;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Permit types: list, definition, draft composition, new version, atomic publication (Permits, PM-03).
/// Rights: read <c>Registry.View</c>, change <c>Permit.EditType</c>, publish <c>Permit.PublishType</c>.
/// </summary>
[ApiController]
[Route("api/v1/permit-types")]
[Authorize]
public sealed class PermitTypesController(
    ListPermitTypesHandler list,
    GetPermitTypeHandler get,
    CreatePermitTypeHandler create,
    ReplacePermitTypeHandler replace,
    DeletePermitTypeHandler delete,
    PublishPermitTypeHandler publish,
    OpenPermitTypeVersionHandler openVersion,
    GetPermitTypeUsageHandler usage) : ControllerBase
{
    /// <summary>Paged list of types. Right <c>Registry.View</c>.</summary>
    /// <param name="category"><c>Air</c>, <c>Water</c>, <c>Waste</c> or <c>Other</c>.</param>
    /// <param name="status"><c>Draft</c> or <c>Published</c>.</param>
    /// <param name="q">Substring of code or name.</param>
    /// <param name="limit">Page size 1..500 (default 50).</param>
    /// <param name="cursor">Code of the last type of the previous page.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<PagedResult<PermitTypeListItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        [FromQuery] string? category, [FromQuery] string? status, [FromQuery] string? q,
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await list.HandleAsync(new CursorRequest(limit == 0 ? 50 : limit, cursor), category, status, q, ct).ConfigureAwait(false));

    /// <summary>
    /// Full definition of a type: the draft if there is one, otherwise the published one. Right <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Type code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}")]
    [ProducesResponseType<PermitTypeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitTypeDto>> Get(string code, CancellationToken ct)
        => Ok(await get.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// How many permits of the type and how many rows in each of its published tables (counts only; PM-03b2).
    /// Right <c>Registry.View</c>, as for reading a type.
    /// </summary>
    /// <param name="code">Type code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}/usage")]
    [ProducesResponseType<PermitTypeUsageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitTypeUsageDto>> Usage(string code, CancellationToken ct)
        => Ok(await usage.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>Creates a type as a draft (with a copy of another type if needed). Right <c>Permit.EditType</c>.</summary>
    /// <param name="request">Code, name, category, <c>copyFromCode</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost]
    [RequestSizeLimit(PermitTypeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<PermitTypeDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreatePermitTypeRequest request, CancellationToken ct)
    {
        var created = await create.HandleAsync(request, ct).ConfigureAwait(false);
        return CreatedAtAction(nameof(Get), new { code = created.Code }, created);
    }

    /// <summary>
    /// Replaces the definition DRAFT entirely (tables, columns, lists, checks). Right
    /// <c>Permit.EditType</c>. The <c>rowVersion</c> token is from the last read.
    /// </summary>
    /// <param name="code">Type code.</param>
    /// <param name="request">Full composition and token.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{code}")]
    [RequestSizeLimit(PermitTypeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<PermitTypeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitTypeDto>> Replace(
        string code, [FromBody] ReplacePermitTypeRequest request, CancellationToken ct)
        => Ok(await replace.HandleAsync(code, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Deletes a never-published type with no permits. Right <c>Permit.EditType</c>.
    /// </summary>
    /// <param name="code">Type code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(string code, CancellationToken ct)
    {
        await delete.HandleAsync(code, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Publishes the draft ATOMICALLY: header, all tables and hidden lists - in one transaction. Right
    /// <c>Permit.PublishType</c>.
    /// </summary>
    /// <param name="code">Type code.</param>
    /// <param name="request">Reason (at least 10 characters) and draft token.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/publish")]
    [RequestSizeLimit(PermitTypeLimits.MaxRequestBodyBytes)]
    [ProducesResponseType<PermitTypeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitTypeDto>> Publish(
        string code, [FromBody] PublishPermitTypeRequest request, CancellationToken ct)
        => Ok(await publish.HandleAsync(code, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Opens a draft of a new version of a published type. Right <c>Permit.EditType</c>.
    /// </summary>
    /// <param name="code">Type code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/new-version")]
    [ProducesResponseType<PermitTypeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PermitTypeDto>> NewVersion(string code, CancellationToken ct)
        => Ok(await openVersion.HandleAsync(code, ct).ConfigureAwait(false));
}
