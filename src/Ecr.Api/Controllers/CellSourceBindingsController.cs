// src/Ecr.Api/Controllers/CellSourceBindingsController.cs
using Ecr.Api.Security;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.External;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ D-603: bindings of a template monthly-column cell to a PI tag with its own window (<c>ext.CellSourceBinding</c>) —
/// configuration. Value sync is a separate job; this controller only configures.
/// </summary>
/// <remarks>⚠ Permissions are checked by the handler (architecture rule 7), not by an attribute.</remarks>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class CellSourceBindingsController(
    ListCellBindingsHandler list,
    CreateCellBindingsHandler create,
    UpdateCellBindingHandler update,
    DeactivateCellBindingHandler deactivate,
    ConvertLegacyMapsHandler convert,
    CellBindingSupportHandler support) : ControllerBase
{
    /// <summary>
    /// ✎ integ-pi-binding-next AC-1: whether the table's cells can be bound to PI (a Q-17 table with month routing cannot,
    /// with an explanation key). Permission <c>Integration.View</c> or <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="tableDefId">Template table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>The table does not exist or was deleted: <c>404 ECR-INT-0405</c> (<c>table</c>).</remarks>
    [HttpGet("tables/{tableDefId:int}/cell-binding-support")]
    [ProducesResponseType<CellBindingSupportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Support(int tableDefId, CancellationToken ct)
        => Ok(await support.GetAsync(tableDefId, ct).ConfigureAwait(false));

    /// <summary>Current bindings of a template table. Permission <c>Integration.View</c> or <c>Integration.Manage</c>.</summary>
    /// <param name="tableDefId">Template table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>Table missing or deleted — <c>404 ECR-INT-0405</c> (<c>table</c>).</remarks>
    [HttpGet("tables/{tableDefId:int}/cell-bindings")]
    [ProducesResponseType<IReadOnlyList<CellBindingDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(int tableDefId, CancellationToken ct)
        => Ok(await list.ListAsync(tableDefId, ct).ConfigureAwait(false));

    /// <summary>
    /// Binds several monthly columns of one row to one tag (N bindings in one transaction); <c>dryRun</c> —
    /// only shows what would result, and the window limits. Permission <c>Integration.Manage</c> and the <c>Manage</c> grant on the table's projects.
    /// </summary>
    /// <param name="request">Row, columns, entity and source field, aggregation, window, manual value permission.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// <c>201</c> (dry run — <c>200</c>); <c>409 ECR-INT-0409</c> (<c>bindingTargetIsFormula</c>,
    /// <c>bindingTargetHasLegacyMap</c>, <c>bindingRoutedTable</c>, <c>bindingCellTaken</c>); <c>422 ECR-INT-0422</c>
    /// (<c>bindingNotMonthColumn</c>, <c>bindingTargetNotNumeric</c>, <c>bindingColumnsNotOneTable</c>, <c>cellWindow.*</c>).
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("cell-bindings")]
    [ProducesResponseType<CreateCellBindingsResult>(StatusCodes.Status201Created)]
    [ProducesResponseType<CreateCellBindingsResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateCellBindingsCommand request, CancellationToken ct)
    {
        var result = await create.HandleAsync(request, ct).ConfigureAwait(false);
        if (result.DryRun)
        {
            return Ok(result);
        }

        return Created(new Uri($"/api/v1/tables/{result.Bindings[0].TableDefId}/cell-bindings", UriKind.Relative), result);
    }

    /// <summary>
    /// Changes the aggregation, series shape, window and manual value permission. Permission <c>Integration.Manage</c> and the <c>Manage</c> grant.
    /// </summary>
    /// <param name="id">Binding.</param>
    /// <param name="request">New settings; <c>rowVersion</c> — the version the client saw.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>Removed or missing — <c>404</c>; <c>rowVersion</c> mismatch — <c>409 cellBindingConcurrency</c>.</remarks>
    [HttpPut("cell-bindings/{id:int}")]
    [ProducesResponseType<CellBindingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateCellBindingCommand request, CancellationToken ct)
        => Ok(await update.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Removes a binding (<c>IsActive = 0</c>): PI values and manual value marks remain. Permission
    /// <c>Integration.Manage</c> and the <c>Manage</c> grant.
    /// </summary>
    /// <param name="id">Binding.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("cell-bindings/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await deactivate.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// ✎ D-603 step 10: "Convert to binding" — field mappings to a single cell within a source entity, table or
    /// template version (exactly one) become bindings with the same tag, aggregation and calendar month; cell values
    /// do not change, human values remain manual. <c>dryRun</c> — a summary of each mapping without writing. Permission
    /// <c>Integration.Manage</c> and the <c>Manage</c> grant on the projects of each table (without the grant — a row denial).
    /// </summary>
    /// <param name="request">Limits, selected mappings, dry run.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// <c>200</c> both in a dry run and after applying (a repeat — an empty list); <c>404</c> — no limits;
    /// <c>409 legacyMapChanged</c> — the mapping changed between the dry run and the write; <c>422 ECR-REQ-0422</c>
    /// (<c>legacyConversionScope</c>, <c>legacyConversionTooMany</c>).
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("cell-bindings/convert-legacy")]
    [ProducesResponseType<ConvertLegacyMapsResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ConvertLegacy([FromBody] ConvertLegacyMapsCommand request, CancellationToken ct)
        => Ok(await convert.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Window limits for the 12 months of the year in the table project's time zone (local time and UTC) — the same rule as in sync, so that
    /// the client does not duplicate the logic. Permission <c>Integration.View</c> or <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="request">Year, window, table (for the time zone; without it — the site's default time zone).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("cell-bindings/window-preview")]
    [ProducesResponseType<CellWindowPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> WindowPreview([FromBody] CellWindowPreviewRequest request, CancellationToken ct)
        => Ok(await list.PreviewAsync(request, ct).ConfigureAwait(false));
}
