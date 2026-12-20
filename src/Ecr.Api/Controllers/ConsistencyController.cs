using Ecr.Application.Common;
using Ecr.Application.Consistency;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Consistency check findings log and running the check on demand.</summary>
/// <remarks>
/// ⛔ The LOG itself remains read-only, like the audit: a finding is closed by
/// whoever removed the cause, not by whoever looks at it. There is no "acknowledge"
/// action here and there will not be — this is a direct human decision on <c>Q15-03</c>
/// (directive no. 15, decision 2): a finding disappears by itself when the next check
/// passes.
///
/// ⚠ The <c>POST /run</c> action follows from exactly this decision. If a finding
/// cannot be dismissed with a mark, the only way to remove a fixed finding from view is
/// to run the check again; until then it ran only on the nightly schedule, and
/// whoever removed the cause in the morning saw it in the list until the next night.
/// </remarks>
[ApiController]
[Route("api/v1/consistency")]
[Authorize]
public sealed class ConsistencyController(
    GetConsistencyIssuesHandler issues,
    GetConsistencySummaryHandler summary,
    RunConsistencyCheckHandler run) : ControllerBase
{
    /// <summary>
    /// Загальні лічильники знахідок за вагою для смуги показників.
    /// Право <c>System.ViewHealth</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Лічильники рахуються по ВСЬОМУ журналу, а не по сторінці: сторінка
    /// курсорна, і сума по ній збрехала б про стан системи. Без права —
    /// <c>403</c>, а не нулі. Знахідки не розрізняються за проєктами (журнал
    /// системний, право адміністративне), тож прихованих документів тут немає.
    /// </remarks>
    [HttpGet("summary")]
    [ProducesResponseType<ConsistencySummary>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ConsistencySummary>> Summary(
        [FromQuery] bool openOnly, CancellationToken ct)
        => Ok(await summary.HandleAsync(openOnly, ct).ConfigureAwait(false));

    /// <summary>
    /// Знахідки перевірки узгодженості. Право <c>System.ViewHealth</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ До цього ендпоінта <c>aud.ConsistencyIssue</c> не читав НІХТО —
    /// ні сервер, ні клієнт. З продукту було видно лише кількість за типом
    /// (лічильник <c>ecr.consistency.issues</c>), тобто «є 12 знахідок
    /// <c>BROKEN_FK</c>» без жодного способу дізнатися, де саме.
    ///
    /// ⚠ Пагінація курсорна: таблиця росте від кожного нічного прогону, і
    /// стеля одного проходу — тисяча знахідок.
    ///
    /// ⚠ <c>message</c> у відповіді — український текст, який записала сама
    /// задача. Він НЕ локалізується: каталог рядків існує для відмов API
    /// (<c>err.*</c>), не для цього журналу.
    /// </remarks>
    [HttpGet("issues")]
    [ProducesResponseType<ConsistencyIssuePage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]

    // ⚠ `422`, not `400`: a page size outside the limits is a violation of a
    // RULE (`BusinessRuleException` → `ECR-REQ-0422`), not a syntactically
    // invalid request. What the pipeline really returns is declared: verified
    // by the test `Розмір_сторінки_понад_максимум_відхиляється_а_не_обрізається_мовчки`.
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ConsistencyIssuePage>> Issues(
        [FromQuery] string? ruleCode,
        [FromQuery] bool openOnly,
        [FromQuery] int? severity,
        [FromQuery] string? q,
        [FromQuery] int limit,
        [FromQuery] string? cursor,
        CancellationToken ct)
    {
        // ⚠ `limit == 0` means "the client did not name a size" — the default
        // `int` value that comes from a missing parameter. The same shape as in
        // `AuditController`: the limits are checked by the handler, because the rule about page
        // size must hold regardless of where it was called from.
        var page = new CursorRequest(limit == 0 ? 50 : limit, cursor);

        return Ok(await issues
            .HandleAsync(ruleCode, openOnly, severity, q, page, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прогін перевірки узгодженості на вимогу. Право <c>System.RunJob</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>System.RunJob</c> — одне з восьми прав, які сід видає і які не
    /// перевіряв жоден обробник (<c>BE-28</c>). Це його перший викликач.
    ///
    /// ⚠ <c>202</c>, не <c>200</c>: перевірка ходить по всіх партиціях і в
    /// відповідь укластися не може. Стан клієнт дочитує тим самим
    /// <c>GET /api/v1/jobs/{jobId}</c>, яким уже показує будь-який прогрес.
    ///
    /// ⚠ Перевірка вже в черзі або вже виконується — <c>409</c>
    /// (<c>ECR-JOB-0409</c>) із її <c>jobId</c>, а не другий повний обхід тих
    /// самих таблиць.
    /// </remarks>
    [HttpPost("run")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Run(
        [FromBody] RunConsistencyCheckRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The permission is checked by the handler (architecture rule 7): it is dangerous,
        // and the decision must be made in the same place where the job is queued.
        var jobId = await run.HandleAsync(request.Reason, ct).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }
}

/// <summary>Запит на прогін перевірки узгодженості.</summary>
/// <param name="Reason">
/// Причина; обов'язкова, потрапляє в журнал безпеки (<c>aud.SecurityEvent</c>).
/// </param>
public sealed record RunConsistencyCheckRequest(string Reason);
