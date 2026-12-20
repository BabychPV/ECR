// src/Ecr.Api/Controllers/ProjectWindowSettingsController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 2): system default project window offset and the switch for auto-returning months after the year ends.
/// Right: global <c>Project.Manage</c> (like creating projects and period policies).
/// </summary>
[ApiController]
[Route("api/v1/settings/project-window")]
[Authorize]
public sealed class ProjectWindowSettingsController(ProjectWindowSettingsHandlers handlers) : ControllerBase
{
    /// <summary>Current values and limits.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ProjectWindowSettingsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await handlers.GetAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Попередній перегляд: проєкти «як у системі», вікна яких зсунуться (рік не завершився), ті, чинне число яких стане
    /// власним (рік завершився), і шаблони, що блокують зміну (ширші за нове вікно свого проєкту).
    /// </summary>
    /// <param name="request">New values.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("preview")]
    [ProducesResponseType<ProjectWindowSettingsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Preview([FromBody] ProjectWindowSettingsInput request, CancellationToken ct)
        => Ok(await handlers.PreviewAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Зберігає з причиною; проєкти «як у системі» із завершеним роком отримують чинне число як власне. Шаблон, ширший
    /// за нове вікно свого проєкту, — 409 з переліком. Станів періодів не веде — це робить задача станів.
    /// </summary>
    /// <param name="request">New values and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut]
    [ProducesResponseType<ProjectWindowSettingsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put([FromBody] SaveProjectWindowSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(request, ct).ConfigureAwait(false));
}
