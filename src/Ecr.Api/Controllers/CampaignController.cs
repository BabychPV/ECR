using Ecr.Application.Reporting;
using Ecr.Application.Reporting.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Огляд кампанії звітності: усі проєкти одного періоду (<c>BE-22</c>).</summary>
/// <remarks>
/// ⛔ Окремий контролер, а не дія в <c>ReportsController</c>: там межа — це
/// <c>rpt.*</c>, опис звіту і зріз. Тут же питання інше й ширше за звітність —
/// «на якому етапі кампанія в кожному проєкті», і відповідь складається з
/// документів, аркушів і зрізів разом.
/// </remarks>
[ApiController]
[Route("api/v1/campaign")]
[Authorize]
public sealed class CampaignController(GetCampaignDocumentsHandler documents) : ControllerBase
{
    /// <summary>
    /// ✎ campaign-attention (B1/B2/B4): кампанія ПО ДОКУМЕНТАХ усіх проєктів періоду — підсумки, проєкти й сторінка рядків
    /// «спершу найгірші». Право <c>Report.ViewCampaign</c>.
    /// </summary>
    /// <param name="periodKey">Період кампанії (<c>Рік*100 + Номер</c>).</param>
    /// <param name="filter">Чип: <c>Attention</c> (типово), <c>Overdue</c>, <c>AtRisk</c>, <c>Rework</c>, <c>OnTrack</c>, <c>Done</c>, <c>All</c>; смуга потоку — <c>HasDraft</c>, <c>HasSubmitted</c>, <c>HasRejected</c>.</param>
    /// <param name="projectId">Лише цей проєкт.</param>
    /// <param name="search">Пошук у коді й назві документа, шаблоні й коді проєкту.</param>
    /// <param name="cursor">Курсор наступної сторінки з попередньої відповіді.</param>
    /// <param name="limit">Розмір сторінки (1–100, типово 50).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Межі грантів немає (<c>Q15-07</c>); імена тих, хто має діяти, — розширення B2 (рішення власника 16.12), див.
    /// <see cref="GetCampaignDocumentsHandler"/>.
    /// </remarks>
    [HttpGet("documents")]
    [ProducesResponseType<CampaignDocumentsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Documents(
        [FromQuery] int periodKey,
        [FromQuery] CampaignDocumentFilter? filter,
        [FromQuery] int? projectId,
        [FromQuery] string? search,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
        => Ok(await documents.HandleAsync(
                new CampaignDocumentsQuery(periodKey, filter ?? CampaignDocumentFilter.Attention, projectId, search, cursor, limit), ct)
            .ConfigureAwait(false));
}
