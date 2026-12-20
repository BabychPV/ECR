using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 7, batch 2, P8b, §10.5): "Return from archive" for an archived project and the state of the queued nightly
/// return. The action right is <c>Project.Unarchive</c> (global, automatically granted to nobody — P7) plus <c>Project.Manage</c> with the
/// <c>Manage</c> grant; the state is read by the project manager. ✎ archive-tails: <c>DELETE</c> cancels the queued return.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:int}/unarchive")]
[Authorize]
public sealed class ProjectUnarchiveController(UnarchiveProjectHandler handler) : ControllerBase
{
    /// <summary>Whether a nightly return of the project's year from the archive is queued (<c>pending</c> is <c>null</c>: no).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="projectId">Project.</param>
    /// <param name="request">Reason (mandatory, ≤ 400) and the new own window offset.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost]
    [ProducesResponseType<UnarchiveProjectResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<UnarchiveProjectResult>> Unarchive(
        int projectId, [FromBody] UnarchiveProjectRequest request, CancellationToken ct)
        => Ok(await handler.HandleAsync(projectId, request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ archive-tails: скасовує поставлене нічне повернення — запит стає <c>Cancelled</c>, проєкт лишається в архіві.
    /// </summary>
    /// <remarks>
    /// Права — як у <c>POST</c>. <c>409 ECR-PRD-0409</c>: <c>unarchiveNotPending</c> (нічого не поставлено),
    /// <c>unarchiveCancelTooLate</c> (нічне обслуговування вже почалось); <c>404</c> — проєкт невидимий.
    /// </remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(int projectId, CancellationToken ct)
    {
        await handler.CancelAsync(projectId, ct).ConfigureAwait(false);
        return NoContent();
    }
}
