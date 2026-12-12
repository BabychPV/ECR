// src/Ecr.Api/Controllers/ProjectWindowController.cs
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (етап 2): вікно проєкту, правило шаблону в проєкті, власник проєкту. Права — <c>Project.Manage</c> у
/// проєкті й грант <c>Manage</c>.
/// </summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectWindowController(
    PreviewProjectWindowHandler preview,
    ChangeProjectWindowHandler change,
    SetProjectTemplateRuleHandler setRule,
    SetProjectOwnerHandler setOwner) : ControllerBase
{
    /// <summary>
    /// Попередній перегляд зміни вікна: нове вікно, періоди й шаблони, стан яких зміниться сьогодні, і шаблони, ширші за нове
    /// вікно (збереження їх відхилить).
    /// </summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="request">Нове власне зміщення; <c>null</c> — «як у системі».</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{id:int}/window/preview")]
    [ProducesResponseType<ProjectWindowPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PreviewWindow(
        int id, [FromBody] ProjectWindowPreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await preview.HandleAsync(id, request.OffsetDays, ct).ConfigureAwait(false));
    }

    /// <summary>Змінює вікно проєкту з причиною; далі — наздоганяння станів періодів.</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="request">Нове власне зміщення й причина.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("{id:int}/window")]
    [ProducesResponseType<ProjectWindowChangeResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeWindow(
        int id, [FromBody] ChangeProjectWindowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await change.HandleAsync(id, request.OffsetDays, request.Reason, ct).ConfigureAwait(false));
    }

    /// <summary>Правило шаблону в проєкті: вид, набір зсувів, зміщення вікна шаблону, автоповернення.</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="projectTemplateId">Рядок шаблону в проєкті.</param>
    /// <param name="request">Правило.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("{id:int}/templates/{projectTemplateId:int}/rule")]
    [ProducesResponseType<ProjectTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetTemplateRule(
        int id, int projectTemplateId, [FromBody] SetProjectTemplateRuleRequest request, CancellationToken ct)
        => Ok(await setRule.HandleAsync(id, projectTemplateId, request, ct).ConfigureAwait(false));

    /// <summary>Власник проєкту; <c>null</c> — зняти.</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="request">Новий власник.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("{id:int}/owner")]
    [ProducesResponseType<ProjectOwnerView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetOwner(int id, [FromBody] SetProjectOwnerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await setOwner.HandleAsync(id, request.UserId, ct).ConfigureAwait(false));
    }
}
