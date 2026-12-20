// src/Ecr.Api/Controllers/RowWindowMapsController.cs
using Ecr.Application.Sources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// PI "attribute → column, window = row" bindings (<c>ext.RowWindowMap</c>): settings (HSE301 A1,
/// FEATURE-HSE301-VIEW §4.4).
/// </summary>
/// <remarks>
/// ⚠ Rights are checked by the handler (architectural rule 7), not by an attribute. Pulling values is a separate job;
/// this controller only configures.
/// </remarks>
[ApiController]
[Route("api/v1/row-window-maps")]
[Authorize]
public sealed class RowWindowMapsController(
    ListRowWindowMapsHandler maps,
    CreateRowWindowMapHandler create,
    UpdateRowWindowMapHandler update,
    DeleteRowWindowMapHandler delete) : ControllerBase
{
    /// <summary>Bindings; by <paramref name="tableDefId"/> and/or <paramref name="sourceEntityId"/> — only the matching ones. Right <c>Integration.View</c> or <c>Integration.Manage</c>.</summary>
    /// <param name="tableDefId">Table; <c>null</c> — all.</param>
    /// <param name="sourceEntityId">Source entity that has a source in the binding; <c>null</c> — any.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<RowWindowMapDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(
        [FromQuery] int? tableDefId, [FromQuery] int? sourceEntityId, CancellationToken ct)
        => Ok(await maps.ListAsync(tableDefId, sourceEntityId, ct).ConfigureAwait(false));

    /// <summary>One binding with its sources. Right <c>Integration.View</c> or <c>Integration.Manage</c>.</summary>
    /// <param name="id">Binding.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}")]
    [ProducesResponseType<RowWindowMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
        => Ok(await maps.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates a row window binding. Right <c>Integration.Manage</c> and the <c>Manage</c> grant on every project that
    /// uses the target column.
    /// </summary>
    /// <param name="request">Table, columns (target, start, end, selector), fold, unit, thresholds, sources.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// Window — columns of type <c>Date</c>, target — <c>Decimal</c> (<c>422 ECR-INT-0422</c>); a second binding for the same
    /// target column — <c>409 ECR-INT-0409</c>. The trace is in the structural change log.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost]
    [ProducesResponseType<RowWindowMapDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateRowWindowMapCommand request, CancellationToken ct)
    {
        var created = await create.HandleAsync(request, ct).ConfigureAwait(false);

        return Created(new Uri($"/api/v1/row-window-maps/{created.Id}", UriKind.Relative), created);
    }

    /// <summary>
    /// Full replacement of the binding settings: window, selector, fold, thresholds, <c>isActive</c> (pause and resume),
    /// sources. The table and target column do not change. Right <c>Integration.Manage</c> and the <c>Manage</c> grant.
    /// </summary>
    /// <param name="id">Binding.</param>
    /// <param name="request">New settings; <c>rowVersion</c> — the version the client saw.</param>
    /// <param name="ct">Cancellation.</param>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPut("{id:int}")]
    [ProducesResponseType<RowWindowMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateRowWindowMapCommand request, CancellationToken ct)
        => Ok(await update.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Deletes a binding for which nothing has been pulled yet. Right <c>Integration.Manage</c> and the <c>Manage</c> grant.
    /// </summary>
    /// <param name="id">Binding.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// A binding with provenance records — <c>409 ECR-INT-0409</c>: the way out is pause (<c>isActive = false</c>).
    /// </remarks>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }
}
