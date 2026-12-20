// src/Ecr.Api/Controllers/ProjectRolloverSettingsController.cs
using Ecr.Application.Projects.Rollover;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ project-window (stage 5b, §8.1): system defaults for year rollover (<c>Projects.Rollover.*</c>).</summary>
[ApiController]
[Route("api/v1/settings/project-rollover")]
[Authorize]
public sealed class ProjectRolloverSettingsController(ProjectRolloverSettingsHandlers handlers) : ControllerBase
{
    /// <summary>Чинні системні налаштування переходу року.</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<ProjectRolloverSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await handlers.GetAsync(ct).ConfigureAwait(false));

    /// <summary>Зберігає системні налаштування переходу року.</summary>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut]
    [ProducesResponseType<ProjectRolloverSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put([FromBody] SaveProjectRolloverDefaultsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(request, ct).ConfigureAwait(false));
}
