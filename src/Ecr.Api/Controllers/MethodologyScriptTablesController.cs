using Ecr.Application.Calculations.Scripting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Live tables by code - hints for the methodology script editor (MS).</summary>
[ApiController]
[Route("api/v1/methodologies/script/tables")]
[Authorize]
public sealed class MethodologyScriptTablesController(GetScriptTablesHandler tables) : ControllerBase
{
    /// <summary>
    /// Живі таблиці за кодами — колонки (тип, одиниця, місяць) і псевдоніми місячних входів для підказок редактора.
    /// Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="codes">Table codes, comma-separated (up to 50); <c>Template.Table</c> - with the template code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>A code that is not among the live tables is absent from the response; a code in several templates yields several entries.</remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ScriptTableDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<ScriptTableDto>>> Tables([FromQuery] string? codes, CancellationToken ct)
        => Ok(await tables.HandleAsync(codes, ct).ConfigureAwait(false));
}
