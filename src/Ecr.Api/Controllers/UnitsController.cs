using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Units;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>Units of measure and conversions.</summary>
[ApiController]
[Route("api/v1/units")]
[Authorize]
public sealed class UnitsController(
    ListUnitsHandler list, ConvertUnitHandler convert, CreateUnitHandler create,
    UnitUsageHandler usage, DeleteUnitHandler delete, GetUnitHandler get, UpdateUnitHandler update)
    : ControllerBase
{
    /// <summary>Одиниця для форми редагування разом із <c>rowVersion</c>.</summary>
    /// <param name="id">Ідентифікатор одиниці.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}")]
    [ProducesResponseType<UnitDetail>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UnitDetail>> Get(int id, CancellationToken ct)
        => Ok(await get.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Змінює позначення, назву і — поки на одиницю ніщо не посилається — коефіцієнти.</summary>
    /// <param name="id">Ідентифікатор одиниці.</param>
    /// <param name="request">Нові позначення, назва, множник і зсув.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Потребує <c>If-Match</c> із <c>rowVersion</c>: немає — <c>422 ECR-REQ-0422</c>,
    /// чужа версія — <c>409 ECR-UOM-0409</c>. Код, розмірність і ознака базової не змінюються.
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<UnitDetail>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<UnitDetail>> Update(
        int id, [FromBody] UpdateUnitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();

        return Ok(await update
            .HandleAsync(id, request.SymbolL10n, request.NameL10n, request.FactorToBase, request.OffsetToBase, ifMatch, ct, request.Limits)
            .ConfigureAwait(false));
    }

    /// <summary>Де використовується одиниця: перші 20 посилань і загальна кількість.</summary>
    /// <param name="id">Ідентифікатор одиниці.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> Usage(int id, CancellationToken ct)
        => Ok(await usage.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Видаляє одиницю, на яку ніхто не посилається.</summary>
    /// <param name="id">Ідентифікатор одиниці.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Одиниця з посиланнями не видаляється — <c>409 ECR-UOM-0409</c>, а
    /// перелік залежних лежить у <c>details.references</c>.
    /// </remarks>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Перелік одиниць із їхніми розмірностями.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Розмірність віддається разом із одиницею: без неї клієнт не може
    /// перевірити нічого — ні того, що конверсія можлива, ні того, що
    /// величини сумісні (ФВ-16.2).
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<UnitRef>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<UnitRef>>> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Заводить нову похідну одиницю (UI-аудит, lane 4: доти жоден шлях,
    /// доступний людині, не існував — `Uom.EditCatalog`).
    /// </summary>
    /// <param name="request">Код, позначення, назва, розмірність, коефіцієнти.</param>
    /// <param name="ct">Токен скасування.</param>
    // ⚠ `201 Created`, not `200 OK` (audit 2026-09-16, §9): all the other
    // creating routes of the API return `201` with `Location`
    // (`RegistriesController.Create`, `ProjectsController`, `SecurityController`,
    // `DocumentsController`). A single route that answers differently forces the
    // client to keep an exception just for it.
    //
    // ⛔ The comment is deliberately `//`, not `<remarks>`: the action's XML doc ends up in the
    // OpenAPI document `description` and from there in the contract snapshot — the history
    // of our audit does not belong in the client contract.
    [HttpPost]
    [ProducesResponseType<UnitRef>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UnitRef>> Create(
        [FromBody] CreateUnitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var unit = await create
            .HandleAsync(
                request.Code, request.SymbolL10n, request.NameL10n,
                request.DimensionId, request.FactorToBase, request.OffsetToBase, ct)
            .ConfigureAwait(false);

        var created = new UnitRef(
            unit.Id, unit.Code, unit.DimensionId, unit.FactorToBase, unit.OffsetToBase,
            SymbolL10n: unit.SymbolL10n.Values, NameL10n: unit.NameL10n.Values, IsBase: unit.IsBase);

        // `Location` points to the list: there is no separate "single unit" route in the API,
        // and inventing one just for the header would mean adding an
        // endpoint nobody asked for.
        return CreatedAtAction(nameof(List), null, created);
    }

    /// <summary>
    /// Конвертує значення між одиницями.
    /// </summary>
    /// <param name="request">Значення і коди одиниць.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Конверсія можлива <b>лише в межах однієї розмірності</b>. Перехід
    /// «маса ↔ об'єм» — не конверсія, а контекстний коефіцієнт (щільність), і
    /// він живе в константах методології, а не в <c>uom.Conversion</c>
    /// (ФВ-16.5, <c>D-75</c>).
    /// </remarks>
    [HttpPost("convert")]
    // ⛔ The response type is declared EXPLICITLY, and the body is a named record, not an
    // anonymous object. Otherwise the OpenAPI schema is left with an empty 200,
    // there is nothing to generate a client type from, and the client describes the response
    // with a handwritten interface — with an error in a field name that nobody
    // will notice (`A7-16`, `A7-32`).
    [ProducesResponseType<ConvertUnitResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Convert(
        [FromBody] ConvertUnitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var value = await convert
            .HandleAsync(request.Value, request.FromUnit, request.ToUnit, ct)
            .ConfigureAwait(false);

        return Ok(new ConvertUnitResponse(value, request.ToUnit));
    }
}

/// <summary>Запит на конверсію.</summary>
/// <param name="Value">Значення; <c>decimal</c>, бо <c>float</c> заборонений (<c>D-30</c>).</param>
/// <param name="FromUnit">Код вихідної одиниці.</param>
/// <param name="ToUnit">Код цільової одиниці.</param>
public sealed record ConvertUnitRequest(decimal Value, string FromUnit, string ToUnit);

/// <summary>Результат конверсії одиниць.</summary>
/// <param name="Value">Значення у цільовій одиниці.</param>
/// <param name="Unit">Код цільової одиниці.</param>
public sealed record ConvertUnitResponse(decimal Value, string Unit);

/// <summary>Запит на зміну одиниці.</summary>
/// <param name="SymbolL10n">Позначення мовами каталогу.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="FactorToBase">Множник; змінюється лише в одиниці без посилань.</param>
/// <param name="OffsetToBase">Зсув; змінюється лише в одиниці без посилань.</param>
/// <param name="Limits">The numbers the unit can carry, also of a used unit; left out - they stay as they are.</param>
public sealed record UpdateUnitRequest(
    IReadOnlyDictionary<string, string> SymbolL10n,
    IReadOnlyDictionary<string, string> NameL10n,
    decimal FactorToBase,
    decimal OffsetToBase,
    UnitLimits? Limits = null);

/// <summary>Запит на заведення нової похідної одиниці.</summary>
/// <param name="Code">Код, унікальний серед одиниць.</param>
/// <param name="SymbolL10n">Позначення мовами каталогу.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="DimensionId">Розмірність — має існувати в <c>uom.Dimension</c>.</param>
/// <param name="FactorToBase">Множник переходу до базової одиниці розмірності.</param>
/// <param name="OffsetToBase">Зсув; ненульовий лише для одиниць температури.</param>
public sealed record CreateUnitRequest(
    string Code,
    IReadOnlyDictionary<string, string> SymbolL10n,
    IReadOnlyDictionary<string, string> NameL10n,
    byte DimensionId,
    decimal FactorToBase,
    decimal OffsetToBase);
