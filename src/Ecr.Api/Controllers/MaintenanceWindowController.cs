using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P7b): стан вікна обслуговування нічного перенесення року в архів — для банера
/// в оболонці застосунку.
/// </summary>
[ApiController]
[Route("api/v1/maintenance/window")]
[Authorize]
public sealed class MaintenanceWindowController(IMaintenanceWindow window) : ControllerBase
{
    /// <summary>Чинне вікно обслуговування; <c>window = null</c> — вікна немає.</summary>
    /// <remarks>
    /// Без права: будь-який користувач, що увійшов, має знати, що збереження може стати на паузу; відповідь не несе
    /// нічого таємного (стан, рік, межі часу). Читається з кешем вузла ~5 с (<see cref="IMaintenanceWindow"/>);
    /// прострочений стан = вікна немає. <c>Cache-Control: no-store</c>.
    /// </remarks>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet]
    [ProducesResponseType<MaintenanceWindowView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var status = await window.ReadAsync(ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        return Ok(MaintenanceWindowView.From(status));
    }
}
