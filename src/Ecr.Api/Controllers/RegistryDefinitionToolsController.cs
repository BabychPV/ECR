using Ecr.Application.Registries.Dto;
using Ecr.Application.Registries.Keys;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Registry builder tools that store nothing: checks of a definition against existing data
/// before saving (FEATURE-REGISTRY-TABLES §4.5, §7.1).
/// </summary>
/// <remarks>
/// ⚠ A separate controller, not more actions in <see cref="RegistriesController"/>: that one already carries seventeen
/// handlers, while this is "what if" reading that grows with its own steps (keys — RT-11,
/// rules — RT-17b).
/// </remarks>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistryDefinitionToolsController(CheckRegistryKeyHandler checkKey) : ControllerBase
{
    /// <summary>
    /// Live check for duplicates of a future key among existing entries. Right
    /// <c>Registry.EditDefinition</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Key fields in part order and text comparison.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The same algorithm as key publishing: "no duplicates" here means that publishing
    /// will not reject with <c>409 existingDuplicates</c> on the same data.
    /// </remarks>
    [HttpPost("{code}/keys/check")]
    [ProducesResponseType<RegistryKeyCheckResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RegistryKeyCheckResponse>> CheckKey(
        string code, [FromBody] RegistryKeyCheckRequest request, CancellationToken ct)
        => Ok(await checkKey.HandleAsync(code, request, ct).ConfigureAwait(false));
}
