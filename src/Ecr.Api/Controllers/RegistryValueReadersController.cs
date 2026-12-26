using Ecr.Application.Registries.Retirement;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Who reads the values of a registry.</summary>
[ApiController]
[Route("api/v1/registries/{code}/value-readers")]
[Authorize]
public sealed class RegistryValueReadersController(GetRegistryValueReadersHandler handler) : ControllerBase
{
    /// <summary>Which formulas and scripts read the values about to be changed. Right <c>Registry.EditData</c> or the grant <c>Write</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="field">Codes of the fields with a changed value.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<RegistryValueReadersDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryValueReadersDto>> Get(string code, [FromQuery] string[]? field, CancellationToken ct)
        => Ok(await handler.HandleAsync(code, field ?? [], ct).ConfigureAwait(false));
}
