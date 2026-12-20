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
    /// <summary>A unit for the edit form together with <c>rowVersion</c>.</summary>
    /// <param name="id">Unit identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}")]
    [ProducesResponseType<UnitDetail>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UnitDetail>> Get(int id, CancellationToken ct)
        => Ok(await get.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Changes the symbol, the name and — while nothing references the unit — the coefficients.</summary>
    /// <param name="id">Unit identifier.</param>
    /// <param name="request">New symbols, name, factor and offset.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Requires <c>If-Match</c> with <c>rowVersion</c>: missing — <c>422 ECR-REQ-0422</c>,
    /// a foreign version — <c>409 ECR-UOM-0409</c>. The code, dimension and base-unit flag do not change.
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
            .HandleAsync(id, request.SymbolL10n, request.NameL10n, request.FactorToBase, request.OffsetToBase, ifMatch, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Where a unit is used: the first 20 references and the total count.</summary>
    /// <param name="id">Unit identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> Usage(int id, CancellationToken ct)
        => Ok(await usage.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Deletes a unit that nothing references.</summary>
    /// <param name="id">Unit identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ A unit with references is not deleted — <c>409 ECR-UOM-0409</c>, and
    /// the list of dependents is in <c>details.references</c>.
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

    /// <summary>List of units with their dimensions.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The dimension is returned together with the unit: without it the client cannot
    /// verify anything — neither that a conversion is possible, nor that
    /// the quantities are compatible (FR-16.2).
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<UnitRef>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<UnitRef>>> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Creates a new derived unit (UI audit, lane 4: until then no path
    /// available to a person existed — `Uom.EditCatalog`).
    /// </summary>
    /// <param name="request">Code, symbol, name, dimension, coefficients.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// Converts a value between units.
    /// </summary>
    /// <param name="request">Value and unit codes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A conversion is possible <b>only within a single dimension</b>. A transition
    /// "mass ↔ volume" is not a conversion but a contextual coefficient (density), and
    /// it lives in the methodology constants, not in <c>uom.Conversion</c>
    /// (FR-16.5, <c>D-75</c>).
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

/// <summary>Conversion request.</summary>
/// <param name="Value">Value; <c>decimal</c>, because <c>float</c> is forbidden (<c>D-30</c>).</param>
/// <param name="FromUnit">Source unit code.</param>
/// <param name="ToUnit">Target unit code.</param>
public sealed record ConvertUnitRequest(decimal Value, string FromUnit, string ToUnit);

/// <summary>Result of a unit conversion.</summary>
/// <param name="Value">Value in the target unit.</param>
/// <param name="Unit">Target unit code.</param>
public sealed record ConvertUnitResponse(decimal Value, string Unit);

/// <summary>Request to change a unit.</summary>
/// <param name="SymbolL10n">Symbol in the catalog languages.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="FactorToBase">Factor; changes only for a unit without references.</param>
/// <param name="OffsetToBase">Offset; changes only for a unit without references.</param>
public sealed record UpdateUnitRequest(
    IReadOnlyDictionary<string, string> SymbolL10n,
    IReadOnlyDictionary<string, string> NameL10n,
    decimal FactorToBase,
    decimal OffsetToBase);

/// <summary>Request to create a new derived unit.</summary>
/// <param name="Code">Code, unique among units.</param>
/// <param name="SymbolL10n">Symbol in the catalog languages.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="DimensionId">Dimension — must exist in <c>uom.Dimension</c>.</param>
/// <param name="FactorToBase">Factor for conversion to the dimension's base unit.</param>
/// <param name="OffsetToBase">Offset; non-zero only for temperature units.</param>
public sealed record CreateUnitRequest(
    string Code,
    IReadOnlyDictionary<string, string> SymbolL10n,
    IReadOnlyDictionary<string, string> NameL10n,
    byte DimensionId,
    decimal FactorToBase,
    decimal OffsetToBase);
