using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Лічильники черги фонових задач.</summary>
/// <remarks>
/// ⚠ A separate controller on the same <c>api/v1/jobs</c> prefix rather than an action in
/// <see cref="JobsController"/>: that one is created manually in several tests, and
/// each new constructor parameter would break them with no connection to
/// the subject. The literal <c>summary</c> takes precedence over <c>{jobId}</c> - the route
/// <c>GET /jobs/{jobId}</c> does not intercept it (verified by a test).
/// </remarks>
[ApiController]
[Route("api/v1/jobs")]
[Authorize]
public sealed class JobsSummaryController(GetJobsSummaryHandler summary) : ControllerBase
{
    /// <summary>
    /// Лічильники черги для смуги показників: виконуються, у черзі, провали й
    /// успіхи за добу, середня затримка старту. Право <c>System.ViewHealth</c>
    /// — або <c>mine=true</c> для ВЛАСНИХ задач.
    /// </summary>
    /// <param name="mine">Own jobs only; does not require <c>System.ViewHealth</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Та сама межа, що в переліку: без <c>mine</c> і без права — <c>403</c>,
    /// не нулі; параметра з ідентифікатором автора немає. Віддаються лише
    /// числа — без тексту провалів і без посилань на документи.
    /// </remarks>
    [HttpGet("summary")]
    [ProducesResponseType<JobsSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobsSummary>> Summary([FromQuery] bool mine, CancellationToken ct)
        => Ok(await summary.HandleAsync(mine, ct).ConfigureAwait(false));
}
