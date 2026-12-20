using Ecr.Application.Permits.Groups;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Permit type groups ("Water" = several types): name, description, composition; a group is a Lookup target through a hidden registry
/// <c>PRMG_&lt;CODE&gt;</c> (Permits, PRMG). Rights: read <c>Registry.View</c> (+ S18 prohibition on the group registry),
/// change <c>Permit.EditType</c>.
/// </summary>
[ApiController]
[Route("api/v1/permit-groups")]
[Authorize]
public sealed class PermitGroupsController(
    ListPermitGroupsHandler list,
    GetPermitGroupHandler get,
    CreatePermitGroupHandler create,
    UpdatePermitGroupHandler update,
    ReplacePermitGroupTypesHandler replaceTypes,
    DeletePermitGroupHandler delete) : ControllerBase
{
    /// <summary>All groups with composition and usage (there are dozens: no paging). Right <c>Registry.View</c>.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PermitGroupDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>A group by code with the <c>rowVersion</c> token. Right <c>Registry.View</c>.</summary>
    /// <param name="code">Group code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}")]
    [ProducesResponseType<PermitGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitGroupDto>> Get(string code, CancellationToken ct)
        => Ok(await get.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates a group (together with the hidden registry <c>PRMG_&lt;CODE&gt;</c> and the initial composition). Right <c>Permit.EditType</c>.
    /// </summary>
    /// <param name="request">Code, name, description, composition.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost]
    [ProducesResponseType<PermitGroupDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreatePermitGroupRequest request, CancellationToken ct)
    {
        var created = await create.HandleAsync(request, ct).ConfigureAwait(false);
        return CreatedAtAction(nameof(Get), new { code = created.Code }, created);
    }

    /// <summary>
    /// Змінює назву, опис і активність групи (деактивація - <c>isActive = false</c>; використану групу видаляти не можна).
    /// Право <c>Permit.EditType</c>. Токен <c>rowVersion</c> - з останнього читання.
    /// </summary>
    /// <param name="code">Group code.</param>
    /// <param name="request">Name, description, activity, token.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{code}")]
    [ProducesResponseType<PermitGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitGroupDto>> Update(
        string code, [FromBody] UpdatePermitGroupRequest request, CancellationToken ct)
        => Ok(await update.HandleAsync(code, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Замінює склад групи цілком (єдиний шлях зміни складу): коди ОПУБЛІКОВАНИХ типів у порядку показу. Тип може бути
    /// у кількох групах. Право <c>Permit.EditType</c>. Токен <c>rowVersion</c> - з останнього читання.
    /// </summary>
    /// <param name="code">Group code.</param>
    /// <param name="request">Type codes and token.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{code}/types")]
    [ProducesResponseType<PermitGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitGroupDto>> ReplaceTypes(
        string code, [FromBody] ReplacePermitGroupTypesRequest request, CancellationToken ct)
        => Ok(await replaceTypes.HandleAsync(code, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Видаляє групу, яку не використовує жоден шаблон (інакше <c>409 ECR-PRM-4098</c>: лише деактивація).
    /// Право <c>Permit.EditType</c>.
    /// </summary>
    /// <param name="code">Group code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(string code, CancellationToken ct)
    {
        await delete.HandleAsync(code, ct).ConfigureAwait(false);
        return NoContent();
    }
}
