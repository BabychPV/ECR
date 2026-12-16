using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (етап 7, §10.1–10.2): готовність року проєкту до архіву й дія «не подається» (зняття аркуша з
/// очікування). Право — керування проєктом; хто не бачить усіх документів проєкту — <c>403</c>.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:int}")]
[Authorize]
public sealed class ProjectArchiveReadinessController(ArchiveReadinessHandlers handlers) : ControllerBase
{
    /// <summary>
    /// Готовність року: що заважає кнопці «Archive» і автоматичній позначці, не подані й подані-непогоджені аркуші,
    /// знятих з очікування, діючі зняття.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("archive-readiness")]
    [ProducesResponseType<ArchiveReadinessView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ArchiveReadinessView>> Get(int projectId, CancellationToken ct)
        => Ok(await handlers.GetAsync(projectId, ct).ConfigureAwait(false));

    /// <summary>
    /// Аркуші одного документа з місяцями, повернутими на доопрацювання (і відхиленими з них), — для відкритої групи панелі
    /// готовності. Документ без повернутого — порожній перелік.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("archive-readiness/returned/{documentId:long}")]
    [ProducesResponseType<ArchivePendingDocumentSheets>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ArchivePendingDocumentSheets>> GetDocumentSheets(int projectId, long documentId, CancellationToken ct)
        => Ok(await handlers.GetDocumentSheetsAsync(projectId, documentId, ct).ConfigureAwait(false));

    /// <summary>«Не подається»: знімає аркуш (чи весь документ) з очікування за період (чи весь рік) з причиною.</summary>
    /// <remarks>
    /// <c>409 ECR-PRD-0409</c>: <c>waiverSubmittedOrApproved</c> (серед охоплених є поданий чи погоджений),
    /// <c>waiverExists</c>, <c>projectArchivedWaiver</c>; <c>422</c>: причина порожня чи задовга, період не з проєкту,
    /// нічого знімати; <c>404</c> — документа (рядка складу) немає в проєкті або він невидимий.
    /// </remarks>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="request">Ціль і причина.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("sheet-waivers")]
    [ProducesResponseType<SheetPeriodWaiverView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SheetPeriodWaiverView>> Create(
        int projectId, [FromBody] CreateSheetWaiverRequest request, CancellationToken ct)
    {
        var created = await handlers.CreateAsync(projectId, request, ct).ConfigureAwait(false);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    /// <summary>Скасовує зняття з очікування: аркуш знову очікується (уже скасоване — <c>204</c> без змін).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="waiverId">Зняття.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("sheet-waivers/{waiverId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Revoke(int projectId, int waiverId, CancellationToken ct)
    {
        await handlers.RevokeAsync(projectId, waiverId, ct).ConfigureAwait(false);
        return NoContent();
    }
}
