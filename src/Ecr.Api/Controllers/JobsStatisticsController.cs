using Ecr.Api.Security;
using Ecr.Application.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Статистика продуктивності фонових задач.</summary>
/// <remarks>
/// ⚠ A separate controller on the <c>api/v1/jobs</c> prefix - for the same reason as
/// <see cref="JobsSummaryController"/>: <see cref="JobsController"/> is created manually in several tests. The literal
/// <c>statistics</c> takes precedence over <c>{jobId}</c>.
/// </remarks>
[ApiController]
[Route("api/v1/jobs")]
[Authorize]
public sealed class JobsStatisticsController(GetJobStatisticsHandler statistics) : ControllerBase
{
    /// <summary>
    /// Статистика завершених запусків за вікно <c>[from, to)</c> у порівнянні з попереднім вікном
    /// <c>[compareFrom, from)</c>: підсумок, групи (тип / проєкт / документ / автор), найдовші запуски й погодинне
    /// навантаження. Право <c>System.ViewHealth</c> — або <c>mine=true</c> для ВЛАСНИХ запусків.
    /// </summary>
    /// <param name="from">Start of the window (inclusive).</param>
    /// <param name="to">End of the window (exclusive); the window is up to 32 days.</param>
    /// <param name="compareFrom">Start of the previous window; up to 32 days before <paramref name="from"/>.</param>
    /// <param name="groupBy"><c>type</c> (default), <c>project</c>, <c>document</c> or <c>author</c>.</param>
    /// <param name="mine">Own runs only; does not require <c>System.ViewHealth</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Та сама межа, що в переліку: без <c>mine</c> і без права — <c>403</c>, не порожня статистика. Нічого не
    /// змінює. Джерело — історія завершених запусків (<c>itg.JobRunHistory</c>), а не журнал <c>/jobs</c>.
    /// </remarks>
    [HttpGet("statistics")]
    // ⛔ S-9 (audit 17.12): a heavy query without a rate limit - the same limit as in search (30 per 10 s per user).
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<JobStatistics>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<JobStatistics>> Statistics(
        [FromQuery] DateTimeOffset from, [FromQuery] DateTimeOffset to, [FromQuery] DateTimeOffset compareFrom,
        [FromQuery] string? groupBy, [FromQuery] bool mine, CancellationToken ct)
        => Ok(await statistics.HandleAsync(from, to, compareFrom, groupBy, mine, ct).ConfigureAwait(false));
}
