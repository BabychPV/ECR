using Ecr.Application.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>External data sources.</summary>
/// <remarks>
/// ⚠ There is no write to an external source here and there will not be: PI AF is **exclusively
/// a source** (<c>D-44</c>, FR-11.5). There is no paired "publish to AF" endpoint
/// even as a stub.
/// </remarks>
[ApiController]
[Route("api/v1/sources")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.SourceEntity)] // ✎ L-review #1300 MED-4: in the trash — not changed and not run
public sealed class SourcesController(
    ListSourceEntitiesHandler list,
    CollectFromSourceHandler collect,
    Ecr.Application.Sources.PreviewMappingHandler preview,
    Ecr.Application.Sources.CreateSourceEntityHandler create,
    Ecr.Application.Sources.BindSourceEntityRegistryHandler bindRegistry,
    Ecr.Application.Sources.SetSourceEntityRegistryPolicyHandler registryPolicy,
    Ecr.Application.Sources.SetSourceEntityKeyAttributeHandler keyAttribute,
    Ecr.Application.Sources.ResolveSourceElementIdsHandler elementIds,
    Ecr.Application.Sources.SetSourceEntityColumnsHandler columns,
    Ecr.Application.Sources.SourceDryRunHandler dryRun,
    Ecr.Application.Sources.SourceStreamFromRolesHandler streamFromRoles,
    Ecr.Application.Sources.SetSourceEntityActiveHandler active) : ControllerBase
{
    /// <summary>
    /// Enables or disables a single collection entity (fx-source-entity-active-toggle). Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">New state.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ A disabled entity is not collected by the schedule, the button, or the sync of events, a registry or a calculation stream, and is not
    /// counted in the source health gaps; the schedule stays in the database and returns on enabling. Repeating the same
    /// state — no write (idempotent). The change is written to the structural change log.
    /// </remarks>
    [HttpPut("{id:int}/active")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetActive(int id, [FromBody] SetSourceEntityActiveRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await active.HandleAsync(id, request.IsActive, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Trial read of an entity by months (PI wizard, step 4; integ-pi-source-wizard lane 4): events, sums of Value
    /// role columns, unmatched values of Dimension role columns. Nothing is stored. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity with column roles.</param>
    /// <param name="request">Months <c>yyyy-MM</c> (at most 12), the project for the time zone, dictionaries of Dimension columns.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The event month is by the Start role in the site time zone. PI is read one month at a time, with a ceiling of events per month
    /// (<c>truncated</c>) and a wait limit (<c>503 ECR-INT-0503</c>). Without roles — <c>422</c> (<c>dryRunNoColumns</c>);
    /// wrong months or dictionaries — <c>422</c> (<c>dryRunInvalid</c>).
    /// </remarks>
    [HttpPost("{id:int}/dry-run")]
    [ProducesResponseType<Ecr.Application.Sources.SourceDryRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DryRun(
        int id, [FromBody] Ecr.Application.Sources.SourceDryRunRequest request, CancellationToken ct)
        => Ok(await dryRun.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Calculation stream fields from the entity's column roles (assignment A of the PI wizard; integ-pi-source-wizard lane 5): event ID,
    /// key, range, date, watermark, query, view columns. No write. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/stream-config")]
    [ProducesResponseType<Ecr.Application.Sources.SourceStreamFromRolesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> StreamConfig(int id, CancellationToken ct)
        => Ok(await streamFromRoles.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Replaces the read method and the chosen columns with roles of a collection entity (PI wizard, step 3; integ-pi-source-wizard).
    /// Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Read method, query (<c>Sql</c> only), the columns in full.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Columns that are not chosen are not stored. Exactly one <c>Key</c> (also writes the key attribute), at most one
    /// <c>Start</c>/<c>End</c>/<c>ChangedAt</c>; a view, a query and an event template need <c>Start</c> — otherwise
    /// <c>422 ECR-REQ-0422</c> (<c>sourceColumns*</c>). The query is a single SELECT only (<c>querySelectOnly</c>). Changing the key by
    /// which synchronized records already exist — <c>422</c> (<c>keyAttributeLocked</c>). The source is not contacted.
    /// </remarks>
    [HttpPut("{id:int}/columns")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetColumns(
        int id, [FromBody] SetSourceEntityColumnsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await columns
            .HandleAsync(id, new Ecr.Application.Sources.SetSourceEntityColumnsCommand(request.ReadMethod, request.Sql, request.Columns), ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Sets or clears the business key attribute of a collection entity (PI-FLOW-C2, AC-8). Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Key attribute; <c>null</c> — matching by AF <c>ID</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ An empty attribute or one longer than 128 characters — <c>422 ECR-REQ-0422</c> (<c>keyAttributeInvalid</c>).
    /// The change is written to the structural change log; repeating the same value — no write.
    /// </remarks>
    [HttpPut("{id:int}/key-attribute")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetKeyAttribute(
        int id, [FromBody] SetSourceEntityKeyAttributeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await keyAttribute.HandleAsync(id, request.KeyAttribute, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: the administrator's choice — the AF element ID for an entity with an ambiguous name (only from
    /// the candidates of this name). Right <c>Integration.Manage</c>; written to the structural change log.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Element ID.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("{id:int}/element-id")]
    [ProducesResponseType<Ecr.Application.Sources.SourceElementIdItem>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetElementId(
        int id, [FromBody] SetSourceEntityElementIdRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await elementIds.ChooseAsync(id, request.ElementId, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Replaces the registry sync policy from this collection entity (<c>D-212</c>).
    /// Right <c>Integration.Manage</c> and the right to the data of the bound registry —
    /// <c>Registry.EditData</c> or the <c>Write</c> grant.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">The whole policy.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The entity is not bound to a registry — <c>422 ECR-REQ-0422</c>
    /// (<c>registrySyncPolicyNotBound</c>); an invalid body — <c>422 ECR-REQ-0422</c>
    /// (<c>registrySyncPolicyInvalid</c>). The change is written to the structural change log.
    /// </remarks>
    [HttpPut("{id:int}/registry/policy")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetRegistryPolicy(
        int id, [FromBody] SetRegistrySyncPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await registryPolicy
            .HandleAsync(
                id,
                new Ecr.Application.Sources.SetRegistrySyncPolicyCommand(
                    request.OnMissingInSource, request.ValidFromAttribute, request.ValidToAttribute, request.ValidToInclusive),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Creates a collection entity from a source catalog position (<c>FR-13.11</c>).
    /// Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="request">Connection and catalog position.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The code is already taken in this connection — <c>409 ECR-INT-0409</c>
    /// (<c>err.ECR-INT-0409.sourceEntityDuplicate</c>), not a second row.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")]
    [HttpPost]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateSourceEntityRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await create
            .HandleAsync(
                new Ecr.Application.Sources.CreateSourceEntityCommand(
                    request.DataSourceId, request.Code, request.DisplayName, request.EntityPath, request.SourceKind, request.Kind, request.KeyAttribute),
                ct)
            .ConfigureAwait(false);

        return Created(new Uri("/api/v1/sources", UriKind.Relative), created);
    }

    /// <summary>
    /// Binds a collection entity to a registry or unbinds it (<c>FR-8.11</c>).
    /// Right <c>Integration.Manage</c> and, in addition, the right to edit the data of the
    /// registry — <c>Registry.EditData</c> or the <c>Write</c> grant on this registry.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Registry; <c>null</c> — unbind.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The data right is checked for the target registry, and on unbinding or
    /// rebinding — for the current one too: after binding, sync writes to the registry as
    /// <c>svc-integration</c>, so binding is a delegation of the right to its data.
    /// Without the right — <c>403 ECR-AUTH-0403</c>. <c>D-202</c>, addendum 2026-09-29
    /// (<c>docs/tz/10-decisions.md</c> §1.19) — a development judgment, pending confirmation.
    /// One entity per registry in a connection (AN-34 L4-01): a registry already held by
    /// another entity of this connection (active or disabled) — <c>409 ECR-INT-0409</c>
    /// (<c>err.ECR-INT-0409.registryAlreadyBound</c>); unbinding the first frees the registry.
    /// </remarks>
    [HttpPut("{id:int}/registry")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BindRegistry(
        int id, [FromBody] BindSourceEntityRegistryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await bindRegistry.HandleAsync(id, request.RegistryDefId, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// List of collection entities. Right <c>Integration.View</c> or <c>Integration.Manage</c> (D9).
    /// </summary>
    /// <remarks>
    /// ⚠ The oldest uncovered gap is returned together with each entity.
    /// The sign of integration health is the coverage log, not silence (INT-3.3):
    /// a source that successfully returns zero points every night and a source that returns
    /// data look the same in the list of runs.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Ports.SourceEntityStatus>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Starts collection for a source entity. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// Collection is idempotent by the natural key: re-running the same
    /// range does not duplicate data (FR-11.3). A source refusal is not an operation failure:
    /// the range goes to catch-up, and the run finishes successfully.
    /// </remarks>
    [HttpPost("{id:int}/collect")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Collect(int id, [FromBody] CollectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ The bounds go as is: conversion to UTC and rejection of an empty
        // range (422) is done by the handler — AFTER the right check (audit B7).

        // ⚠ 202 with a jobId, not 200 with data: collection goes over the network to someone else's
        // system, and its duration is not determined by our code. A synchronous response
        // here is a proxy timeout exactly when the source is slow.
        var jobId = await collect
            .HandleAsync(id, request.FromUtc, request.ToUtc, ct)
            .ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>
    /// Preview of the mapping on real source rows (<c>FR-13.14</c>).
    /// Right <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Source entity.</param>
    /// <param name="fromUtc">Window start; <c>null</c> — a week back.</param>
    /// <param name="toUtc">Window end; <c>null</c> — "now".</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ The response carries not only the links that matched but also the **gaps**: a source
    /// field that fits nowhere; a mapping for which the source has no
    /// row at all; a document column with nothing behind it. A preview of successful
    /// links alone would answer a question nobody asks.
    ///
    /// ⚠ The real rows are what has already been collected (<c>ext.RawDataPoint</c>), not
    /// a live read from the source: the preview must not fail together with the network to
    /// someone else's system.
    /// </remarks>
    [HttpGet("{id:int}/mapping/preview")]
    [ProducesResponseType<Ecr.Application.Sources.MappingPreview>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MappingPreview(
        int id,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        CancellationToken ct)
        => Ok(await preview.HandleAsync(id, fromUtc, toUtc, ct).ConfigureAwait(false));
}

/// <summary>Request to collect.</summary>
/// <param name="FromUtc">Range start.</param>
/// <param name="ToUtc">Range end.</param>
public sealed record CollectRequest(DateTime FromUtc, DateTime ToUtc);

/// <summary>New collection entity — a source catalog position.</summary>
/// <param name="DataSourceId">Connection.</param>
/// <param name="Code">Code in the source.</param>
/// <param name="DisplayName">Label from the catalog.</param>
/// <param name="EntityPath">Path in the source hierarchy.</param>
/// <param name="SourceKind">Who is master (FR-8.9); <c>null</c> — <c>External</c>.</param>
/// <param name="Kind">Entity kind in the source (D-597); <c>null</c> — by code.</param>
/// <param name="KeyAttribute">Business key attribute of a view or template row (AC-8); <c>null</c> — matching by AF <c>ID</c>.</param>
public sealed record CreateSourceEntityRequest(
    int DataSourceId,
    string? Code,
    string? DisplayName,
    string? EntityPath,
    Ecr.Domain.Enums.RegistrySourceKind? SourceKind,
    Ecr.Domain.Enums.SourceEntityKind? Kind = null,
    string? KeyAttribute = null);

/// <summary>Binding of a collection entity to a registry.</summary>
/// <param name="RegistryDefId">Registry; <c>null</c> — unbind.</param>
public sealed record BindSourceEntityRegistryRequest(int? RegistryDefId);

/// <summary>Registry sync policy from AF (<c>D-212</c>).</summary>
/// <param name="OnMissingInSource">What to do with an entry whose element disappeared in the source.</param>
/// <param name="ValidFromAttribute">Validity start attribute; <c>null</c> — do not synchronize.</param>
/// <param name="ValidToAttribute">Validity end attribute; <c>null</c> — do not synchronize.</param>
/// <param name="ValidToInclusive">The end in the source is the last valid day.</param>
public sealed record SetRegistrySyncPolicyRequest(
    Ecr.Domain.Enums.RegistryMissingPolicy OnMissingInSource,
    string? ValidFromAttribute,
    string? ValidToAttribute,
    bool ValidToInclusive);

/// <summary>State of a collection entity: enabled or disabled (fx-source-entity-active-toggle).</summary>
/// <param name="IsActive">Whether to collect from the entity.</param>
public sealed record SetSourceEntityActiveRequest(bool IsActive);

/// <summary>Business key attribute of a collection entity (PI-FLOW-C2, AC-8).</summary>
/// <param name="KeyAttribute">Key attribute; <c>null</c> — matching by AF <c>ID</c>.</param>
public sealed record SetSourceEntityKeyAttributeRequest(string? KeyAttribute);

/// <summary>✎ all1217-pi-data-flow: body of <c>PUT /sources/{id}/element-id</c>.</summary>
/// <param name="ElementId">AF element ID from the name candidates.</param>
public sealed record SetSourceEntityElementIdRequest(string? ElementId);

/// <summary>Read method and the chosen columns of a collection entity in full (integ-pi-source-wizard lane 2).</summary>
/// <param name="ReadMethod">Read method.</param>
/// <param name="Sql">Custom query — for <c>Sql</c> only.</param>
/// <param name="Columns">Chosen columns in display order.</param>
public sealed record SetSourceEntityColumnsRequest(
    Ecr.Domain.Enums.SourceReadMethod ReadMethod,
    string? Sql,
    IReadOnlyList<Ecr.Application.Sources.SourceEntityColumnDto>? Columns);
