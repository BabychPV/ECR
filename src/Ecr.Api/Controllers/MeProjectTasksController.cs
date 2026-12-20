using Ecr.Application.Projects.MyTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ project-window (stage 6, §9 item 5): "My tasks" - project tasks awaiting the current user.</summary>
[ApiController]
[Route("api/v1/me/project-tasks")]
[Authorize]
public sealed class MeProjectTasksController(ListMyProjectTasksHandler tasks) : ControllerBase
{
    /// <summary>
    /// Завдання проєктів, рахуються на льоту (зникають, щойно умову виконано): <c>ActivateProject</c> — чернетка наступного
    /// року, викликач — отримувач сповіщень переходу року з каналом «Мої завдання»; <c>ArchiveSheets</c> — вікно закрите,
    /// а рік не архівується через не подані чи не погоджені аркуші (викликач керує проєктом і бачить усі документи);
    /// <c>AssignYearSource</c> — потоку проєкту бракує проєкту-джерела документів на рік (викликач керує проєктом).
    /// Лише проєкти, які викликач бачить; без заборонених.
    /// </summary>
    /// <param name="limit">Page size 1..200 (default 50).</param>
    /// <param name="cursor">Cursor from the previous response.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ProjectTasksDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(
        [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await tasks.HandleAsync(limit, cursor, ct).ConfigureAwait(false));
}
