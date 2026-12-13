// src/Ecr.Api/Controllers/ProjectWindowSettingsController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (етап 2): системне типове зміщення вікна проєктів і перемикач автоповернення місяців після кінця року.
/// Право — глобальне <c>Project.Manage</c> (як створення проєктів і політик періодів).
/// </summary>
[ApiController]
[Route("api/v1/settings/project-window")]
[Authorize]
public sealed class ProjectWindowSettingsController(ProjectWindowSettingsHandlers handlers) : ControllerBase
{
    /// <summary>Поточні значення й межі.</summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet]
    [ProducesResponseType<ProjectWindowSettingsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await handlers.GetAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Попередній перегляд: проєкти «як у системі», вікна яких зсунуться (рік не завершився), ті, чинне число яких стане
    /// власним (рік завершився), і шаблони, що блокують зміну (ширші за нове вікно свого проєкту).
    /// </summary>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("preview")]
    [ProducesResponseType<ProjectWindowSettingsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Preview([FromBody] ProjectWindowSettingsInput request, CancellationToken ct)
        => Ok(await handlers.PreviewAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Зберігає з причиною; проєкти «як у системі» із завершеним роком отримують чинне число як власне. Шаблон, ширший
    /// за нове вікно свого проєкту, — 409 з переліком. Станів періодів не веде — це робить задача станів.
    /// </summary>
    /// <param name="request">Нові значення й причина.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut]
    [ProducesResponseType<ProjectWindowSettingsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put([FromBody] SaveProjectWindowSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(request, ct).ConfigureAwait(false));
}
