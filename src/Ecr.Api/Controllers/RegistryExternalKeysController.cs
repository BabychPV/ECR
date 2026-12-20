using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// External identifiers of registry entries (<c>FR-8.10</c>, FEATURE-REGISTRY-SYNC S2):
/// the "entry × source element" link by which sync finds the entry.
/// </summary>
/// <remarks>
/// ⚠ The registry is in the path, like in the rest of the registry routes: the right and the grant
/// are checked against it, and the entry and the link are verified to belong to it.
/// </remarks>
[ApiController]
[Route("api/v1/registries/{code}/external-keys")]
[Authorize]
public sealed class RegistryExternalKeysController(
    ListRegistryExternalKeysHandler list,
    BindRegistryExternalKeyHandler bind,
    UnbindRegistryExternalKeyHandler unbind) : ControllerBase
{
    /// <summary>
    /// Links of registry entries, by ascending <c>id</c>. Right <c>Registry.View</c>
    /// or the <c>Read</c> grant on the registry.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="entryId">Only links of this entry.</param>
    /// <param name="dataSourceId">Only links of this source.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="limit">Page size 1..200; <c>0</c> means the default 50.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<PagedResult<RegistryExternalKeyView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        string code,
        [FromQuery] long? entryId,
        [FromQuery] int? dataSourceId,
        [FromQuery] string? cursor,
        [FromQuery] int limit,
        CancellationToken ct)
        => Ok(await list
            .HandleAsync(code, entryId, dataSourceId, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Binds an entry to a source element. Right <c>Registry.EditData</c> or the
    /// <c>Write</c> grant on the registry.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="command">Entry, source, identifier in the source.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The "source + identifier" pair is already bound (to any entry) —
    /// <c>409 ECR-REG-0409</c> (<c>externalKeyTaken</c>), not a second row: the same
    /// source element cannot point to two entries. An entry of another registry or a
    /// deleted one — <c>404</c>.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")] // ✎ #1300: a connection from the trash is not a target
    [HttpPost]
    [ProducesResponseType<RegistryExternalKeyView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Bind(
        string code, [FromBody] BindRegistryExternalKeyCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var created = await bind.HandleAsync(code, command, ct).ConfigureAwait(false);

        return CreatedAtAction(nameof(List), new { code, entryId = created.RegistryEntryId }, created);
    }

    /// <summary>
    /// Unbinds. Right <c>Registry.EditData</c> or the <c>Write</c> grant on the registry.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Link.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>A link of an entry of another registry — <c>404</c>, not a deletion "because the id matched".</remarks>
    [HttpDelete("{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Unbind(string code, long id, CancellationToken ct)
    {
        await unbind.HandleAsync(code, id, ct).ConfigureAwait(false);

        return NoContent();
    }
}
