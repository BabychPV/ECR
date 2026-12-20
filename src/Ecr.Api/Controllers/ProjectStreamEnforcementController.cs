// src/Ecr.Api/Controllers/ProjectStreamEnforcementController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (етап 4, рішення людини 13.12): правила потоків PI на проєкті — «один потік — один об'єкт»
/// (<c>doc.Project.StreamEnforcement</c>). Права — <c>Project.Manage</c> у проєкті й грант <c>Manage</c>.
/// </summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectStreamEnforcementController(
    PreviewStreamEnforcementHandler preview,
    ChangeStreamEnforcementHandler change) : ControllerBase
{
    /// <summary>
    /// Перегляд перед перемиканням: чинний рівень і порушення — потоки проєкту (крім довідкових), прив'язані ще й до проєкту
    /// з перетином дат або в іншому часовому поясі. Нічого не змінює.
    /// </summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{id:int}/stream-enforcement/preview")]
    [ProducesResponseType<ProjectStreamEnforcementPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Preview(int id, CancellationToken ct)
        => Ok(await preview.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Перемикає правила потоків на проєкті з обов'язковою причиною. Увімкнення (<c>Enforced</c>) відмовляє
    /// <c>409 streamEnforcementViolations</c>, поки є порушення; вимкнення (<c>Legacy</c>) порушень не перевіряє. Архівований
    /// проєкт — 409. Запис — у журнал структурних змін.
    /// </summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="request">Рівень і причина.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("{id:int}/stream-enforcement")]
    [ProducesResponseType<ProjectStreamEnforcementView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Change(int id, [FromBody] ChangeStreamEnforcementRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await change.HandleAsync(id, request.Level, request.Reason, ct).ConfigureAwait(false));
    }
}
