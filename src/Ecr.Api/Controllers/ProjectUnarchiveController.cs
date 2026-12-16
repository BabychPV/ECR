using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8b, §10.5): «Повернути з архіву» заархівований проєкт і стан поставленого нічного
/// повернення. Право дії — <c>Project.Unarchive</c> (глобальне, нікому автоматично — П7) плюс <c>Project.Manage</c> із
/// грантом <c>Manage</c>; стан читає керівник проєкту.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:int}/unarchive")]
[Authorize]
public sealed class ProjectUnarchiveController(UnarchiveProjectHandler handler) : ControllerBase
{
    /// <summary>Чи поставлено нічне повернення року проєкту з архіву (<c>pending</c> — <c>null</c>: ні).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet]
    [ProducesResponseType<UnarchiveStateView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UnarchiveStateView>> Get(int projectId, CancellationToken ct)
        => Ok(await handler.GetStateAsync(projectId, ct).ConfigureAwait(false));

    /// <summary>
    /// Повертає проєкт у роботу: рік не переносився — одразу (<c>state = Active</c>); перенесено — нічне повернення року
    /// (<c>state = PendingRestore</c>, <c>restoreRequestId</c>). Нове вікно — щонайменше до сьогодні + 7 днів (П9).
    /// </summary>
    /// <remarks>
    /// ⚠ Обидва результати — <c>200</c>: <c>202</c> у цьому API означає задачу з <c>jobId</c>, а запит черги — не задача.
    /// <c>409 ECR-PRD-0409</c>: <c>unarchivePending</c> (уже поставлено), <c>unarchiveNotArchived</c>,
    /// <c>unarchiveInProgress</c>, <c>templateWindowWider</c>; <c>422</c>: <c>unarchiveReasonRequired</c>,
    /// <c>unarchiveWindowTooShort</c>, зміщення поза межами; <c>403</c> — без права, гранта чи видимості всіх документів.
    /// </remarks>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Причина (обов'язкова, ≤ 400) і нове власне зміщення вікна.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost]
    [ProducesResponseType<UnarchiveProjectResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<UnarchiveProjectResult>> Unarchive(
        int projectId, [FromBody] UnarchiveProjectRequest request, CancellationToken ct)
        => Ok(await handler.HandleAsync(projectId, request, ct).ConfigureAwait(false));
}
