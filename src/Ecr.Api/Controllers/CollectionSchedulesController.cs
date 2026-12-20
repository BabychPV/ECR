using Ecr.Application.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// Schedule for collection from external sources (<c>BE-21b</c>, FR-14.3).
/// Permission for all three actions — <c>Integration.EditSchedule</c>.
/// </summary>
/// <remarks>
/// ⛔ Change and delete require the <c>If-Match</c> header with the
/// <c>rowVersion</c> value from the list. A schedule is edited from a screen that stays
/// open; without a version check a second editor would silently overwrite the first, and
/// this would be discovered from missing data, not from a denial.
/// </remarks>
[ApiController]
[Route("api/v1/collection-schedules")]
[Authorize]
public sealed class CollectionSchedulesController(
    ListCollectionSchedulesHandler list,
    CreateCollectionScheduleHandler create,
    SaveCollectionScheduleHandler save,
    DeleteCollectionScheduleHandler delete) : ControllerBase
{
    /// <summary>Schedules together with the source entity code, connection and queueing state.</summary>
    /// <remarks>
    /// <c>dataSource</c> — connection code: only schedules of its entities
    /// (the schedule tab in the connection drawer). Unknown code — an empty list.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<CollectionScheduleView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] string? dataSource, CancellationToken ct)
        => Ok(await list.HandleAsync(dataSource, ct).ConfigureAwait(false));

    /// <summary>Creates a schedule for a source entity that does not have one yet.</summary>
    /// <remarks>
    /// ⚠ <c>If-Match</c> is not needed here: creation overwrites nothing.
    /// An invalid cron, a window outside 1–366 days or an entity — ECR's own form
    /// (FR-12.8) — <c>422 ECR-REQ-0422</c> BEFORE the write; no entity —
    /// <c>404 ECR-INT-0404</c>; it already has a schedule — <c>409 ECR-JOB-0409</c>.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost]
    [ProducesResponseType<CollectionScheduleView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(
        [FromBody] CreateCollectionScheduleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await create
            .HandleAsync(
                request.SourceEntityId, request.Cron, request.IsEnabled, request.LookbackDays,
                request.DependsOnScheduleId, ct)
            .ConfigureAwait(false);

        return Created(new Uri("/api/v1/collection-schedules", UriKind.Relative), created);
    }

    /// <summary>Changes the cron and enables/disables the schedule; requires <c>If-Match</c>.</summary>
    /// <remarks>
    /// An invalid or overlong cron — <c>422 ECR-REQ-0422</c> BEFORE the write;
    /// someone else's row version — <c>409 ECR-JOB-0409</c>.
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<CollectionScheduleView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(
        int id, [FromBody] UpdateCollectionScheduleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ The header is read from the request, not as a `[FromHeader]` parameter:
        // brackets inside the action's parameter list break the controller parsing
        // by the `EndpointCoverageTests` guards, which read the file TEXT.
        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();

        return Ok(await save
            .HandleAsync(
                id, request.Cron, request.IsEnabled, request.LookbackDays,
                new ScheduleDependencyChange(request.DependsOnScheduleId, request.ClearDependency == true), ifMatch, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes the schedule and removes the job from the scheduler; requires <c>If-Match</c>.
    /// </summary>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();

        await delete.HandleAsync(id, ifMatch, ct).ConfigureAwait(false);

        return NoContent();
    }
}

/// <summary>Schedule creation body.</summary>
/// <param name="SourceEntityId">The source entity to be collected on this schedule.</param>
/// <param name="Cron">Cron expression in Quartz format: 6–7 fields, one of the day fields — <c>?</c>.</param>
/// <param name="IsEnabled">Whether the schedule should be in the scheduler right away.</param>
/// <param name="LookbackDays">
/// Collection look-back window, days (FR-13.15), 1–366; <c>null</c> — default (7).
/// </param>
/// <param name="DependsOnScheduleId">
/// Schedule of the same connection, after whose successful run this one starts (FR-13.15);
/// <c>null</c> — no dependency.
/// </param>
public sealed record CreateCollectionScheduleRequest(
    int SourceEntityId, string Cron, bool IsEnabled, int? LookbackDays = null, int? DependsOnScheduleId = null);

/// <summary>Schedule change body.</summary>
/// <param name="Cron">Cron expression in Quartz format: 6–7 fields, one of the day fields — <c>?</c>.</param>
/// <param name="IsEnabled">Whether the schedule should be in the scheduler.</param>
/// <param name="LookbackDays">
/// Collection look-back window, days (FR-13.15), 1–366; <c>null</c> — keep the existing one.
/// </param>
/// <param name="DependsOnScheduleId">
/// New dependency on a schedule of the same connection (FR-13.15); <c>null</c> — keep the existing one.
/// </param>
/// <param name="ClearDependency"><c>true</c> — remove the dependency (wins over <paramref name="DependsOnScheduleId"/>).</param>
public sealed record UpdateCollectionScheduleRequest(
    string Cron, bool IsEnabled, int? LookbackDays = null, int? DependsOnScheduleId = null, bool? ClearDependency = null);
