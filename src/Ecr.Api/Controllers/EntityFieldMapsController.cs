// src/Ecr.Api/Controllers/EntityFieldMapsController.cs
using Ecr.Application.Sources;
using Ecr.Domain.Entities.External;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;

namespace Ecr.Api.Controllers;

/// <summary>
/// Mapping of an external source field to a document column or a registry field
/// (<c>ext.EntityFieldMap</c>).
/// </summary>
/// <remarks>
/// ⛔ Gap 1 of the parity directive with the old system. Before this controller,
/// creating a mapping had only one path - manual SQL: the domain had factories
/// (<see cref="EntityFieldMap.ToColumn"/>, <see cref="EntityFieldMap.ToRegistryField"/>),
/// but no application handler called them outside tests. The preview
/// (<c>GET /api/v1/sources/{id}/mapping/preview</c>) remains READ-ONLY and is
/// not touched.
/// </remarks>
[ApiController]
[Route("api/v1/entity-field-maps")]
[Authorize]
public sealed class EntityFieldMapsController(
    CreateEntityFieldMapHandler create,
    SetEntityFieldMapPausedHandler pause,
    AcceptSourceUnitChangeHandler acceptUnit,
    DeleteEntityFieldMapHandler delete) : ControllerBase
{
    /// <summary>
    /// Creates a mapping. Right <c>Integration.Manage</c>.
    /// A second (entity, field) pair with the same field - <c>409 ECR-INT-0409</c>.
    /// </summary>
    /// <param name="request">Source entity together with the mapping setup.</param>
    /// <param name="ct">Cancellation.</param>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost]
    [ProducesResponseType<EntityFieldMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateEntityFieldMapRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var command = new CreateEntityFieldMapCommand(
            request.SourceField,
            request.TargetKind,
            request.TargetColumnDefId,
            request.TargetRegistryFieldDefId,
            request.SourceUnitId,
            request.TargetUnitId,
            request.TargetRowKey,
            request.Aggregation);

        return Ok(await create.HandleAsync(request.SourceEntityId, command, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Suspends a mapping. Right <c>Integration.Manage</c> (<c>BE-27</c>).
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ A pause is not a deletion: the mapping stays in place together with its units and
    /// row address, but collection stops writing values through it. This is the standard
    /// way out for a mapping that has already collected data and therefore is not deleted.
    /// </remarks>
    [HttpPost("{id:int}/pause")]
    [ProducesResponseType<EntityFieldMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Pause(int id, CancellationToken ct)
        => Ok(await pause.HandleAsync(id, paused: true, ct).ConfigureAwait(false));

    /// <summary>
    /// Returns a suspended mapping to collection. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/resume")]
    [ProducesResponseType<EntityFieldMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Resume(int id, CancellationToken ct)
        => Ok(await pause.HandleAsync(id, paused: false, ct).ConfigureAwait(false));

    /// <summary>
    /// Accepts a new source unit (<c>FV-16.9</c>). Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="request">The unit the source returns now.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ A unit change at the source STOPS collection (<c>ECR-INT-0422</c>) and is not
    /// accepted by code: a silent conversion "as it seems" gives plausible
    /// numbers whose errors are found at reconciliation a month later. This action is the only
    /// way out of that state, and therefore it leaves a trace in the security journal: who,
    /// when, from which unit to which.
    /// </remarks>
    [HttpPost("{id:int}/accept-unit-change")]
    [ProducesResponseType<EntityFieldMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AcceptUnitChange(
        int id, [FromBody] AcceptSourceUnitChangeRequest? request, CancellationToken ct)
        => Ok(await acceptUnit
            .HandleAsync(id, request?.SourceUnitId, ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Deletes a mapping. Right <c>Integration.Manage</c> (<c>BE-27</c>).
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ A mapping through which data has already been collected is NOT deleted -
    /// <c>409 ECR-INT-0409</c> with the point count and window bounds in
    /// <c>details</c>. A silent disappearance would leave <c>ext.RawDataPoint</c> points
    /// without any explanation of their unit and where they
    /// were written. In response the client offers a pause rather than a retry - the same
    /// pattern as "N cells reference the reference-book record".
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

/// <summary>Request to accept a source unit change (<c>FV-16.9</c>).</summary>
/// <param name="SourceUnitId">
/// The reference-book unit the source returns now; <c>null</c> - the one the collection noticed
/// (<c>pendingSourceUnitChange.actualUnitId</c>).
/// </param>
public sealed record AcceptSourceUnitChangeRequest(int? SourceUnitId);

/// <summary>Request to create a mapping.</summary>
/// <param name="SourceEntityId">Source entity.</param>
/// <param name="SourceField">Field or tag in the source.</param>
/// <param name="TargetKind">Where the value goes: a column or a registry field.</param>
/// <param name="TargetColumnDefId">Target column; required for <see cref="FieldTargetKind.Column"/>.</param>
/// <param name="TargetRegistryFieldDefId">
/// Target registry field; required for <see cref="FieldTargetKind.RegistryField"/>.
/// </param>
/// <param name="SourceUnitId">SOURCE unit (FV-16.9); <c>null</c> - dimensionless.</param>
/// <param name="TargetUnitId">Unit in which the value is stored in ECR; <c>null</c> - dimensionless.</param>
/// <param name="TargetRowKey">Destination row (<c>D-118</c>); <c>null</c> - not materialized.</param>
/// <param name="Aggregation">How period points are collapsed; required together with <paramref name="TargetRowKey"/>.</param>
public sealed record CreateEntityFieldMapRequest(
    int SourceEntityId,
    string SourceField,
    FieldTargetKind TargetKind,
    int? TargetColumnDefId,
    int? TargetRegistryFieldDefId,
    int? SourceUnitId,
    int? TargetUnitId,
    string? TargetRowKey,
    AggregationKind? Aggregation);
