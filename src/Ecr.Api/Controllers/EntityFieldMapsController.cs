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
    /// Заводить мапінг. Право <c>Integration.Manage</c>.
    /// Друга пара (сутність, поле) з тим самим полем - <c>409 ECR-INT-0409</c>.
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
    /// Призупиняє мапінг. Право <c>Integration.Manage</c> (<c>BE-27</c>).
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Пауза — не видалення: мапінг лишається на місці разом з одиницями й
    /// адресою рядка, а збір за ним перестає писати значення. Це і є штатний
    /// вихід для мапінгу, який уже зібрав дані й тому не видаляється.
    /// </remarks>
    [HttpPost("{id:int}/pause")]
    [ProducesResponseType<EntityFieldMapDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Pause(int id, CancellationToken ct)
        => Ok(await pause.HandleAsync(id, paused: true, ct).ConfigureAwait(false));

    /// <summary>
    /// Повертає призупинений мапінг у збір. Право <c>Integration.Manage</c>.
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
    /// Приймає нову одиницю джерела (<c>ФВ-16.9</c>). Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="request">The unit the source returns now.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Зміна одиниці в джерелі ЗУПИНЯЄ збір (<c>ECR-INT-0422</c>) і не
    /// приймається кодом: мовчазна конверсія «як здається» дає правдоподібні
    /// числа, помилку в яких знаходять на звірці через місяць. Ця дія — єдиний
    /// вихід із того стану, і тому вона лишає слід у журналі безпеки: хто,
    /// коли, з якої одиниці на яку.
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
    /// Видаляє мапінг. Право <c>Integration.Manage</c> (<c>BE-27</c>).
    /// </summary>
    /// <param name="id">Mapping.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Мапінг, за яким уже зібрано дані, НЕ видаляється —
    /// <c>409 ECR-INT-0409</c> з лічильником точок і межами вікна в
    /// <c>details</c>. Мовчазне зникнення лишило б точки
    /// <c>ext.RawDataPoint</c> без пояснення того, у якій вони одиниці й куди
    /// лягали. Клієнт у відповідь пропонує паузу, а не повтор запиту — той
    /// самий шаблон, що й «на запис довідника посилаються N комірок».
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

/// <summary>Запит на приймання зміни одиниці джерела (<c>ФВ-16.9</c>).</summary>
/// <param name="SourceUnitId">
/// Одиниця довідника, яку джерело віддає тепер; <c>null</c> — та, що помітив збір
/// (<c>pendingSourceUnitChange.actualUnitId</c>).
/// </param>
public sealed record AcceptSourceUnitChangeRequest(int? SourceUnitId);

/// <summary>Request to create a mapping.</summary>
/// <param name="SourceEntityId">Source entity.</param>
/// <param name="SourceField">Field or tag in the source.</param>
/// <param name="TargetKind">Where the value goes: a column or a registry field.</param>
/// <param name="TargetColumnDefId">Target column; required for <see cref="FieldTargetKind.Column"/>.</param>
/// <param name="TargetRegistryFieldDefId">
/// Поле реєстру-ціль; обов'язкове для <see cref="FieldTargetKind.RegistryField"/>.
/// </param>
/// <param name="SourceUnitId">SOURCE unit (FR-16.9); <c>null</c> - dimensionless.</param>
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
