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
    /// <summary>Розклади разом із кодом сутності джерела, з'єднання і станом постановки.</summary>
    /// <remarks>
    /// <c>dataSource</c> — код з'єднання: лише розклади його сутностей
    /// (вкладка розкладу в шухляді з'єднання). Невідомий код — порожній перелік.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<CollectionScheduleView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] string? dataSource, CancellationToken ct)
        => Ok(await list.HandleAsync(dataSource, ct).ConfigureAwait(false));

    /// <summary>Заводить розклад для сутності джерела, у якої його ще немає.</summary>
    /// <remarks>
    /// ⚠ <c>If-Match</c> тут не потрібен: створення нічого не перезаписує.
    /// Невалідний cron, вікно поза 1–366 днів або сутність — власна форма ECR
    /// (ФВ-12.8) — <c>422 ECR-REQ-0422</c> ДО запису; сутності немає —
    /// <c>404 ECR-INT-0404</c>; розклад у неї вже є — <c>409 ECR-JOB-0409</c>.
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

    /// <summary>Змінює cron і вмикає/вимикає розклад; потребує <c>If-Match</c>.</summary>
    /// <remarks>
    /// Невалідний або задовгий cron — <c>422 ECR-REQ-0422</c> ДО запису;
    /// чужа версія рядка — <c>409 ECR-JOB-0409</c>.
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
    /// Прибирає розклад і знімає задачу з планувальника; потребує <c>If-Match</c>.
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
/// Вікно збору назад, днів (ФВ-13.15), 1–366; <c>null</c> — типове (7).
/// </param>
/// <param name="DependsOnScheduleId">
/// Розклад того ж з'єднання, після успішного прогону якого цей запускається (ФВ-13.15);
/// <c>null</c> — без залежності.
/// </param>
public sealed record CreateCollectionScheduleRequest(
    int SourceEntityId, string Cron, bool IsEnabled, int? LookbackDays = null, int? DependsOnScheduleId = null);

/// <summary>Schedule change body.</summary>
/// <param name="Cron">Cron expression in Quartz format: 6–7 fields, one of the day fields — <c>?</c>.</param>
/// <param name="IsEnabled">Whether the schedule should be in the scheduler.</param>
/// <param name="LookbackDays">
/// Вікно збору назад, днів (ФВ-13.15), 1–366; <c>null</c> — лишити наявне.
/// </param>
/// <param name="DependsOnScheduleId">
/// Нова залежність від розкладу того ж з'єднання (ФВ-13.15); <c>null</c> — лишити наявну.
/// </param>
/// <param name="ClearDependency"><c>true</c> — зняти залежність (перемагає <paramref name="DependsOnScheduleId"/>).</param>
public sealed record UpdateCollectionScheduleRequest(
    string Cron, bool IsEnabled, int? LookbackDays = null, int? DependsOnScheduleId = null, bool? ClearDependency = null);
