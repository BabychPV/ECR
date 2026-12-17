// src/Ecr.Api/Controllers/DocumentAfterSaveController.cs
using Ecr.Api.Security;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ perf phase 2 (людина: «максимально продуктивне рішення для всіх випадків»): що сторінка документа читає ПІСЛЯ
/// збереження комірки — двома запитами замість шести. Доти після PATCH ішли: опитування задачі перерахунку (2 с, ×2),
/// <c>calc-status</c>, тиха перевірка, ще <c>calc-status</c>, <c>tables/status</c> і річний результат перевірки.
/// </summary>
/// <remarks>
/// ⛔ Окремі ендпоінти, а не нові поля старих: <c>GET /jobs/{id}</c>, <c>calc-status</c>, <c>validate</c>,
/// <c>validation</c>, <c>tables/status</c> лишаються як були для решти споживачів. Права — ті самі обробники, тобто ті самі
/// перевірки й відмови. Перевірка лишається під тим самим лімітом на користувача (<see cref="DocumentValidateRateLimitPolicy"/>),
/// очікування задачі — читання, без ліміту.
/// </remarks>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentAfterSaveController(
    GetJobStatusHandler jobStatus,
    GetDocumentCalcStatusHandler calcStatus,
    ValidateDocumentHandler validate,
    GetValidationResultHandler validationResult,
    GetTableStatusHandler tableStatusHandler,
    IBackgroundJobScheduler scheduler,
    GetTableSliceHandler slices,
    GetCalculationIssuesHandler calculationIssues,
    Ecr.Application.Security.IAccessDecisionService access,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// ✎ fx-cell-commit-3-requests: найбільше зрізів, що <c>settle</c> віддає разом із кінцем задачі. Сітка перечитує лише
    /// видимі змонтовані таблиці аркуша; понад межу клієнт їх не просить, а перечитує, як раніше.
    /// </summary>
    public const int MaxSettleTables = 8;

    /// <summary>Найдовше сервер тримає запит, чекаючи кінця задачі.</summary>
    public const int MaxWaitMs = 20_000;

    /// <summary>Перша пауза між читаннями стану задачі, поки сервер чекає; далі вдвічі, до <see cref="MaxPollStep"/>.</summary>
    internal static readonly TimeSpan FirstPollStep = TimeSpan.FromMilliseconds(250);

    /// <summary>Найдовша пауза між читаннями стану задачі.</summary>
    internal static readonly TimeSpan MaxPollStep = TimeSpan.FromSeconds(2);

    /// <summary>Найбільше місяців в одній тихій перевірці (рік + запас).</summary>
    public const int MaxMonths = 13;

    /// <summary>
    /// Кінець перерахунку, поставленого правкою: стан задачі (чекає до <paramref name="waitMs"/>, поки вона в черзі чи
    /// виконується) разом зі станом розрахунку документа за період, прочитаним ПІСЛЯ кінця задачі. Право — як у
    /// <c>GET /jobs/{jobId}</c> і <c>calc-status</c>.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="jobId">Задача перерахунку правки.</param>
    /// <param name="periodKey">Період екрана.</param>
    /// <param name="waitMs">Скільки чекати кінця (0..20000); 0 — відповісти одразу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="tables">
    /// ✎ fx-cell-commit-3-requests: екземпляри таблиць, чиї зрізи сітка перечитала б по кінцю задачі (≤ <see cref="MaxSettleTables"/>,
    /// решта відкидається) — тоді вони в <see cref="JobSettleResponse.Slices"/> (компактна форма, як <c>GET …/tables/{id}/compact</c>).
    /// </param>
    /// <param name="issues">Віддати й проблеми розрахунку (як <c>GET …/calculation-issues</c> з <paramref name="sheetCopyId"/> і <paramref name="year"/>).</param>
    /// <param name="sheetCopyId">Копія аркуша для <paramref name="issues"/>; <c>null</c> — оригінал.</param>
    /// <param name="year">Проблеми всіх місяців року (документ «рік»), як <c>calculation-issues?year=true</c>.</param>
    /// <param name="tableStatus">Віддати й стан таблиць за період (як <c>GET …/tables/status</c>).</param>
    /// <remarks>
    /// Не дочекався — відповідь із поточним станом задачі (<c>Queued</c>/<c>Running</c>), клієнт питає знову. Задачі немає —
    /// <c>404</c>, як і <c>GET /jobs/{jobId}</c>.
    ///
    /// ✎ fx-cell-commit-3-requests (коміт комірки ≤ 3 запити): те, що сторінка перечитувала ОКРЕМИМИ запитами по кінцю задачі
    /// (зрізи, проблеми розрахунку, стан таблиць), — у цій самій відповіді, прочитане ПІСЛЯ кінця задачі тими самими
    /// обробниками (ті самі права: таблиці, якої людина не бачить, у відповіді просто немає). Лише коли задача завершилась і
    /// щось записала (<c>writtenCount</c> ≠ 0 або невідомо): нічого не записано — клієнт нічого й не перечитує. Читання без
    /// побічних дій — тому лишається <c>GET</c>.
    /// </remarks>
    [HttpGet("{id:long}/jobs/{jobId}/settle")]
    // ⛔ S-5 (аудит 17.12): довгий запит (до 20 с) зі зрізами й проблемами розрахунку — у тому самому лічильнику користувача,
    // що й `validate`/`revalidate` (той самий потік «після збереження»); понад межу — 429.
    [EnableRateLimiting(DocumentValidateRateLimitPolicy.PolicyName)]
    [ProducesResponseType<JobSettleResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Settle(
        long id,
        string jobId,
        [FromQuery] int periodKey,
        [FromQuery] int? waitMs,
        CancellationToken ct,
        [FromQuery] long[]? tables = null,
        [FromQuery] bool issues = false,
        [FromQuery] long? sheetCopyId = null,
        [FromQuery] bool year = false,
        [FromQuery] bool tableStatus = false)
    {
        var wait = Math.Clamp(waitMs ?? 0, 0, MaxWaitMs);
        var timer = System.Diagnostics.Stopwatch.StartNew();

        // Повний стан (право, повідомлення, місце в черзі) — на початку й наприкінці; між ними — лише стан задачі, одним
        // читанням (огляд #1078 (1): повний обробник щоразу рахував і місце в черзі — SQL на кожні 200 мс). Пауза росте
        // 250 мс → 2 с: задача правки зазвичай кінчається за секунду, а довга черга не коштує частих читань.
        var job = await jobStatus.HandleAsync(jobId, ct).ConfigureAwait(false);

        // ⛔ S-5 (аудит 17.12): задача ІНШОГО документа — та сама відповідь, що й «задачі немає» (404): інакше стару задачу
        // можна було б «дочікуватись» з будь-якого документа й щоразу діставати важкі читання.
        if (job?.DocumentId is { } jobDocument && jobDocument != id)
        {
            return NotFound();
        }

        var step = FirstPollStep;
        while (job is not null && IsPending(job) && timer.ElapsedMilliseconds < wait)
        {
            var left = TimeSpan.FromMilliseconds(wait - timer.ElapsedMilliseconds);
            await Task.Delay(step < left ? step : left, ct).ConfigureAwait(false);
            step = step * 2 < MaxPollStep ? step * 2 : MaxPollStep;
            var state = (await scheduler.GetStatusAsync(jobId, ct).ConfigureAwait(false)).State;
            if (!IsPendingState(state) || timer.ElapsedMilliseconds >= wait)
            {
                job = await jobStatus.HandleAsync(jobId, ct).ConfigureAwait(false);
            }
        }

        if (job is null)
        {
            return NotFound();
        }

        var status = await calcStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (IsPending(job) || job.WrittenCount == 0)
        {
            return Ok(new JobSettleResponse(job, status));
        }

        var fresh = await SlicesAsync(id, tables, ct).ConfigureAwait(false);
        var calcIssues = issues
            ? await calculationIssues.HandleAsync(id, periodKey, sheetCopyId, ct, year).ConfigureAwait(false)
            : null;
        var tablesStatus = tableStatus
            ? await tableStatusHandler.HandleAsync(id, periodKey, ct).ConfigureAwait(false)
            : null;
        return Ok(new JobSettleResponse(job, status, fresh, calcIssues, tablesStatus));
    }

    /// <summary>
    /// Зрізи названих таблиць після кінця задачі; таблиця, якої людина не бачить чи якої в документі немає, пропускається
    /// (клієнт перечитає її сам — і отримає ту саму відмову, що й доти).
    /// </summary>
    private async Task<IReadOnlyList<CompactTableSliceDto>?> SlicesAsync(long documentId, long[]? tables, CancellationToken ct)
    {
        if (tables is not { Length: > 0 })
        {
            return null;
        }

        // Без користувача в сесії — без зрізів (клієнт перечитає їх сам і дістане ту саму відмову, що й доти).
        if (currentUser.UserId is not { } userId)
        {
            return null;
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var read = new List<CompactTableSliceDto>();
        foreach (var tableInstanceId in tables.Distinct().Take(MaxSettleTables))
        {
            try
            {
                var slice = await slices.HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct).ConfigureAwait(false);
                read.Add(CompactTableSliceDto.From(slice));
            }
            catch (Ecr.Application.Errors.EcrException)
            {
                // Відмова (право, чужа таблиця) — без зрізу: клієнт перечитає його окремо, як доти.
            }
        }

        return read;
    }

    /// <summary>
    /// Тиха перевірка після збереження: перевіряє місяці збережених комірок (як <c>POST …/validate</c> на кожен), і в тій самій
    /// відповіді — стан таблиць, стан розрахунку і, для документа «рік», річний результат перевірки. Право — як у
    /// <c>validate</c>.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="request">Період екрана, місяці перевірки, чи документ «рік».</param>
    /// <param name="clock">Годинник (момент прогону).</param>
    /// <param name="budget">Спільний лічильник прогонів перевірки: місяці понад перший доплачуються з нього.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{id:long}/revalidate")]
    [EnableRateLimiting(DocumentValidateRateLimitPolicy.PolicyName)]
    [ProducesResponseType<RevalidateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Revalidate(
        long id,
        [FromBody] RevalidateRequest request,
        [FromServices] Ecr.Domain.Abstractions.IClock clock,
        [FromServices] DocumentValidateBudget budget,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(budget);

        var anchor = PeriodKey.Parse(request.PeriodKey);
        var months = (request.Months is { Count: > 0 } asked ? asked : [request.PeriodKey])
            .Distinct()
            .Order()
            .Take(MaxMonths)
            .Select(PeriodKey.Parse)
            .ToList();

        // ✎ огляд #1078 (2): кожен місяць — прогін перевірки, як окремий `validate`: перший оплатив обмежувач запиту, решта —
        // з того самого лічильника користувача. Не вистачає — 429 тим самим шляхом, що й обмежувач, нічого не перевіривши.
        if (!budget.TryCharge(HttpContext, months.Count - 1))
        {
            await LoginRateLimiting.RejectAsync(
                    new Microsoft.AspNetCore.RateLimiting.OnRejectedContext { HttpContext = HttpContext, Lease = RefusedLease.Instance },
                    Ecr.Domain.Errors.ErrorCodes.TooManyRequests,
                    DocumentValidateRateLimitPolicy.DetailKey,
                    DocumentValidateRateLimitPolicy.DetailFallback,
                    ct)
                .ConfigureAwait(false);
            return new EmptyResult();
        }

        // Як `validateMonths` клієнта: послідовно (перевірка важка), помилка місяця не зупиняє решту, перша — після всіх.
        var validations = new List<ValidationResultResponse>(months.Count);
        Exception? failure = null;
        foreach (var month in months)
        {
            try
            {
                var messages = await validate.HandleAsync(id, month, ct).ConfigureAwait(false);
                validations.Add(new ValidationResultResponse(
                    id,
                    month.Value,
                    [.. messages.Select(m => ValidationFindingDto.From(m))],
                    Validated: true,
                    ValidatedAt: DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc)));
            }
            catch (Ecr.Application.Errors.NotFoundException) when (month != anchor)
            {
                // ⛔ S-3 (аудит 17.12): місяць поза областю ролі, звуженої місяцями, — не перевіряється й не повертається
                // (перевірка відмовила 404 до прогону). Якір — як і доти: його відмова — відповідь запиту.
            }
            catch (Exception ex) when (ex is Ecr.Application.Errors.EcrException && failure is null)
            {
                failure = ex;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        ValidationResultResponse? year = null;
        if (request.Year)
        {
            var stored = await validationResult.ReadYearAsync(id, anchor, ct).ConfigureAwait(false);
            year = stored is null
                ? new ValidationResultResponse(id, anchor.Value, [], Validated: false)
                : new ValidationResultResponse(
                    id,
                    anchor.Value,
                    [.. stored.Messages.Select(p => ValidationFindingDto.From(p.Message, p.PeriodKey))],
                    Validated: true,
                    ValidatedAt: DateTime.SpecifyKind(stored.RunAt, DateTimeKind.Utc),
                    ValidatedPeriods: stored.ValidatedPeriods);
        }

        var tables = await tableStatusHandler.HandleAsync(id, anchor.Value, ct).ConfigureAwait(false);
        var status = await calcStatus.HandleAsync(id, anchor.Value, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(new RevalidateResponse(validations, year, tables, status));
    }

    private static bool IsPending(JobStatus job)
        => job.State is "Queued" or "Running" || string.Equals(job.EffectiveState, "FannedOut", StringComparison.Ordinal);

    private static bool IsPendingState(string? state) => state is "Queued" or "Running";
}

/// <summary>Кінець перерахунку правки (<c>GET …/jobs/{jobId}/settle</c>).</summary>
/// <param name="Job">Стан задачі — той самий, що <c>GET /jobs/{jobId}</c>.</param>
/// <param name="CalcStatus">Стан розрахунку документа за період — той самий, що <c>calc-status</c>, прочитаний після задачі.</param>
/// <param name="Slices">
/// ✎ fx-cell-commit-3-requests: зрізи названих у запиті таблиць (<c>tables</c>), прочитані після кінця задачі, — лише коли вона
/// завершилась і щось записала; інакше <c>null</c>. Таблиці, якої людина не бачить, тут немає.
/// </param>
/// <param name="CalculationIssues">Проблеми розрахунку (запит <c>issues=true</c>) після кінця задачі; інакше <c>null</c>.</param>
/// <param name="TableStatus">Стан таблиць за період (запит <c>tableStatus=true</c>) після кінця задачі; інакше <c>null</c>.</param>
public sealed record JobSettleResponse(
    JobStatus Job,
    DocumentCalcStatusDto CalcStatus,
    IReadOnlyList<CompactTableSliceDto>? Slices = null,
    Ecr.Application.Calculations.Dto.CalculationIssuesDto? CalculationIssues = null,
    IReadOnlyList<TableStatusDto>? TableStatus = null);

/// <summary>Тиха перевірка після збереження (<c>POST …/revalidate</c>).</summary>
/// <param name="PeriodKey">Період екрана (якір).</param>
/// <param name="Months">Місяці збережених комірок; порожньо — лише якір. Понад 13 — відкидаються.</param>
/// <param name="Year">Документ «рік»: повернути й річний результат перевірки.</param>
public sealed record RevalidateRequest(int PeriodKey, IReadOnlyList<int>? Months = null, bool Year = false);

/// <summary>Відповідь тихої перевірки.</summary>
/// <param name="Validations">Результат кожного перевіреного місяця (як <c>POST …/validate</c>), за зростанням місяця.</param>
/// <param name="YearValidation">Лише <c>Year</c>: як <c>GET …/validation?year=true</c>; інакше <c>null</c>.</param>
/// <param name="TableStatus">Як <c>GET …/tables/status</c> за якорем.</param>
/// <param name="CalcStatus">Як <c>calc-status</c> за якорем.</param>
public sealed record RevalidateResponse(
    IReadOnlyList<ValidationResultResponse> Validations,
    ValidationResultResponse? YearValidation,
    IReadOnlyList<TableStatusDto> TableStatus,
    DocumentCalcStatusDto CalcStatus);

/// <summary>Відмова доплати дозволів перевірки — для спільного шляху відповіді 429 (<c>Retry-After</c> — хвилинне вікно).</summary>
internal sealed class RefusedLease : System.Threading.RateLimiting.RateLimitLease
{
    /// <summary>Єдиний екземпляр.</summary>
    public static readonly RefusedLease Instance = new();

    /// <inheritdoc />
    public override bool IsAcquired => false;

    /// <inheritdoc />
    public override IEnumerable<string> MetadataNames => [System.Threading.RateLimiting.MetadataName.RetryAfter.Name];

    /// <inheritdoc />
    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        if (string.Equals(metadataName, System.Threading.RateLimiting.MetadataName.RetryAfter.Name, StringComparison.Ordinal))
        {
            metadata = TimeSpan.FromMinutes(1);
            return true;
        }

        metadata = null;
        return false;
    }
}
