using Ecr.Application.Workflow.ApprovalQueue;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>"For approval": sheets awaiting a decision by the current user (FR-12.5).</summary>
[ApiController]
[Route("api/v1/me/approval-queue")]
[Authorize]
public sealed class MeApprovalQueueController(ListMyApprovalQueueHandler queue) : ControllerBase
{
    /// <summary>
    /// Подані аркуші, які поточний користувач може затвердити зараз: документ і аркуш видимі йому, крок
    /// маршруту погодження — його ролі, рівень гранта не нижчий за <c>Approve</c>, подав не він сам.
    /// Найдавніші подання першими; без імен схованого.
    /// </summary>
    /// <param name="limit">Page size 1..200 (default 50).</param>
    /// <param name="cursor">Cursor from the previous response.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<ApprovalQueueDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(
        [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await queue.HandleAsync(limit, cursor, ct).ConfigureAwait(false));
}
