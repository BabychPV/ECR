using Ecr.Application.Calculations.Subjects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-calc-subject: розрахунки без документа — суб'єкти (типи факельних розрахунків FLERT_INT_SG…), їхні періоди,
/// прогін і погодження (DESIGN-pi-composition-methodology §4, людина 09.12 Q4 «окремі сутності»).
/// </summary>
/// <remarks>
/// Права: читання <c>Calculation.View</c>, прогін <c>Calculation.Recalculate</c>, погодження <c>Document.ApproveAny</c>.
/// ⛔ Погоджений період незмінний: прогін і повторне погодження — 409.
/// </remarks>
[ApiController]
[Route("api/v1/calc-subjects")]
[Authorize]
public sealed class CalcSubjectsController(CalcSubjectService service) : ControllerBase
{
    /// <summary>Перелік суб'єктів і права поточного користувача.</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<CalcSubjectListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await service.ListAsync(ct).ConfigureAwait(false));

    /// <summary>Періоди суб'єкта (стан, останній прогін), від нових до старих.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/periods")]
    [ProducesResponseType<IReadOnlyList<CalcSubjectPeriodDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Periods(int id, CancellationToken ct)
        => Ok(await service.ListPeriodsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Результати актуального прогону суб'єкта за період.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/periods/{periodKey:int}/results")]
    [ProducesResponseType<CalcSubjectResultsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Results(int id, int periodKey, CancellationToken ct)
        => Ok(await service.ResultsAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>Ставить прогін суб'єкта за період: 202 з <c>jobId</c>.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/run")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Run(int id, int periodKey, CancellationToken ct)
    {
        var jobId = await service.StartRunAsync(id, periodKey, ct).ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>Погоджує період: після цього результати незмінні.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/approve")]
    [ProducesResponseType<CalcSubjectPeriodDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Approve(int id, int periodKey, CancellationToken ct)
        => Ok(await service.ApproveAsync(id, periodKey, ct).ConfigureAwait(false));
}
