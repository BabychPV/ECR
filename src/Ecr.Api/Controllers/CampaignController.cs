using Ecr.Application.Reporting;
using Ecr.Application.Reporting.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Reporting campaign overview: all projects of one period (<c>BE-22</c>).</summary>
/// <remarks>
/// ⛔ A separate controller, not an action in <c>ReportsController</c>: there the boundary is
/// <c>rpt.*</c>, the report description and the slice. Here the question is different and wider than reporting —
/// "at what stage is the campaign in each project", and the answer is composed of
/// documents, sheets and slices together.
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
