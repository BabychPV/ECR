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
    /// Жива перевірка дублікатів майбутнього ключа на наявних записах. Право
    /// <c>Registry.EditDefinition</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="request">Поля ключа в порядку частин і порівняння тексту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Той самий алгоритм, що й публікація ключа: «дублікатів немає» тут означає, що публікація
    /// не відмовить <c>409 existingDuplicates</c> на тих самих даних.
    /// </remarks>
    [HttpPost("{code}/keys/check")]
    [ProducesResponseType<RegistryKeyCheckResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RegistryKeyCheckResponse>> CheckKey(
        string code, [FromBody] RegistryKeyCheckRequest request, CancellationToken ct)
        => Ok(await checkKey.HandleAsync(code, request, ct).ConfigureAwait(false));
}
