// src/Ecr.Api/Controllers/JobWindowsController.cs
using Ecr.Application.Health.JobWindows;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-job-windows-screen (рішення людини 17.12): час фонових задач (нічні вікна й щоденні запуски) — перелік від
/// сервера, попередній перегляд і зміна з причиною; діє без перезапуску служб.
/// </summary>
[ApiController]
[Route("api/v1/settings/job-windows")]
[Authorize]
public sealed class JobWindowsController(JobWindowHandlers handlers) : ControllerBase
{
    /// <summary>Задачі з чинним часом, джерелом, наступним запуском і останнім прогоном (<c>System.ViewHealth</c>).</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<JobWindowsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await handlers.ListAsync(ct).ConfigureAwait(false));

    /// <summary>Наслідки нового значення: наступний запуск, тривалість, перетин із вікнами викладки (лише читання).</summary>
    /// <param name="code">Код задачі.</param>
    /// <param name="request">Нове значення.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{code}/preview")]
    [ProducesResponseType<JobWindowPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Preview(string code, [FromBody] JobWindowPreviewRequest request, CancellationToken ct)
        => Ok(await handlers.PreviewAsync(code, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Зберігає вікна викладки майданчика з причиною (<c>System.ManageJobSchedules</c>); 422 — недійсний перелік або немає
    /// причини. Порожній перелік — вікон немає.
    /// </summary>
    /// <param name="request">Перелік <c>HH:mm-HH:mm</c> через кому й причина.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut("deployment-windows")]
    [ProducesResponseType<DeploymentWindowsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PutDeploymentWindows([FromBody] SaveDeploymentWindowsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveDeploymentWindowsAsync(request, ct).ConfigureAwait(false));

    /// <summary>Зберігає час задачі з причиною (<c>System.ManageJobSchedules</c>); 422 — недійсний формат або немає причини.</summary>
    /// <param name="code">Код задачі.</param>
    /// <param name="request">Нове значення й причина.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut("{code}")]
    [ProducesResponseType<JobWindowPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put(string code, [FromBody] SaveJobWindowRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(code, request, ct).ConfigureAwait(false));
}
