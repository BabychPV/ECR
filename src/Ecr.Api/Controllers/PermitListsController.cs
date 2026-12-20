using Ecr.Application.Permits.Lists;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Permit pick lists: shared reference books, "type-only" lists and tables of the same permit - in one request
/// (Permits, PM-08e). Read - <c>Registry.View</c>; changing values - <c>Registry.EditData</c> (shared reference book) or
/// <c>Permit.EditType</c> ("type-only" list).
/// </summary>
[ApiController]
[Route("api/v1/permit-lists")]
[Authorize]
public sealed class PermitListsController(
    ListPermitListsHandler list,
    GetPermitListHandler get,
    ChangePermitListItemsHandler change) : ControllerBase
{
    /// <summary>
    /// All lists with the number of values and the columns that use them (published types). Right <c>Registry.View</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PermitListDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PermitListDto>>> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>A list with values. Right <c>Registry.View</c>.</summary>
    /// <param name="key">Key: <c>shared:{registryCode}</c>, <c>type:{type}:{table}:{field}</c> or <c>permit:{type}:{table}:{field}</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{key}")]
    [ProducesResponseType<PermitListDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitListDetailDto>> Get(string key, CancellationToken ct)
        => Ok(await get.HandleAsync(key, ct).ConfigureAwait(false));

    /// <summary>
    /// Adds, changes and removes list values: all or nothing. Shared reference book - right <c>Registry.EditData</c> (or
    /// a grant on it), "type-only" - <c>Permit.EditType</c>; a table of the same permit - <c>422</c>.
    /// </summary>
    /// <param name="key">List key.</param>
    /// <param name="request">Changes (1..200).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{key}/items")]
    [RequestSizeLimit(262_144)]
    [ProducesResponseType<PermitListDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitListDetailDto>> Change(
        string key, [FromBody] ChangePermitListItemsRequest request, CancellationToken ct)
        => Ok(await change.HandleAsync(key, request, ct).ConfigureAwait(false));
}
