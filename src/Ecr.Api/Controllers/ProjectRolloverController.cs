// src/Ecr.Api/Controllers/ProjectRolloverController.cs
using Ecr.Application.Projects.Rollover;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.3, §8.5): перехід проєкту на наступний рік — стан і дія «Створити чернетку
/// наступного року». Права перевіряють обробники.
/// </summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectRolloverController(ProjectRolloverHandlers handlers) : ControllerBase
{
    /// <summary>Стан переходу року: попередній і наступний рік, чи створено чернетку, пропонований код.</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/rollover")]
    [ProducesResponseType<ProjectRolloverView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
        => Ok(await handlers.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Створює проєкт наступного року чернеткою: налаштування, шаблони, маршрути, доступи, прив'язки потоків — як у
    /// цього проєкту; документи й дані не переносяться.
    /// </summary>
    /// <param name="id">Проєкт-попередник.</param>
    /// <param name="request">Код наступника (необов'язковий).</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{id:int}/rollover")]
    [ProducesResponseType<ProjectRolloverView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(int id, [FromBody] CreateNextYearProjectRequest? request, CancellationToken ct)
        => Ok(await handlers.CreateAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Зберігає налаштування переходу року на проєкті (<c>null</c> — як у системі).</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut("{id:int}/rollover/settings")]
    [ProducesResponseType<ProjectRolloverView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SaveSettings(int id, [FromBody] SaveProjectRolloverSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveSettingsAsync(id, request, ct).ConfigureAwait(false));
}
