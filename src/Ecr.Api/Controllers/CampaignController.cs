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
    /// ✎ campaign-attention (B1/B2/B4): the campaign BY DOCUMENTS of all projects of the period — totals, projects and a page of rows
    /// "worst first". Permission <c>Report.ViewCampaign</c>.
    /// </summary>
    /// <param name="periodKey">Campaign period (<c>Year*100 + Number</c>).</param>
    /// <param name="filter">Chip: <c>Attention</c> (default), <c>Overdue</c>, <c>AtRisk</c>, <c>Rework</c>, <c>OnTrack</c>, <c>Done</c>, <c>All</c>; stream band — <c>HasDraft</c>, <c>HasSubmitted</c>, <c>HasRejected</c>.</param>
    /// <param name="projectId">Only this project.</param>
    /// <param name="search">Search in the document code and name, template and project code.</param>
    /// <param name="cursor">Cursor of the next page from the previous response.</param>
    /// <param name="limit">Page size (1–100, default 50).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ There is no grant limit (<c>Q15-07</c>); the names of those who must act are an extension of B2 (owner decision 16.12), see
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
