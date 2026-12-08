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
    GetTableStatusHandler tableStatus) : ControllerBase
{
    /// <summary>Найдовше сервер тримає запит, чекаючи кінця задачі.</summary>
    public const int MaxWaitMs = 20_000;

    /// <summary>Як часто сервер перечитує стан задачі, поки чекає.</summary>
    internal static readonly TimeSpan PollStep = TimeSpan.FromMilliseconds(200);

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
    /// <remarks>
    /// Не дочекався — відповідь із поточним станом задачі (<c>Queued</c>/<c>Running</c>), клієнт питає знову. Задачі немає —
    /// <c>404</c>, як і <c>GET /jobs/{jobId}</c>.
    /// </remarks>
    [HttpGet("{id:long}/jobs/{jobId}/settle")]
    [ProducesResponseType<JobSettleResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Settle(
        long id, string jobId, [FromQuery] int periodKey, [FromQuery] int? waitMs, CancellationToken ct)
    {
        var wait = Math.Clamp(waitMs ?? 0, 0, MaxWaitMs);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var job = await jobStatus.HandleAsync(jobId, ct).ConfigureAwait(false);
        while (job is not null && IsPending(job) && timer.ElapsedMilliseconds < wait)
        {
            await Task.Delay(PollStep, ct).ConfigureAwait(false);
            job = await jobStatus.HandleAsync(jobId, ct).ConfigureAwait(false);
        }

        if (job is null)
        {
            return NotFound();
        }

        var status = await calcStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(new JobSettleResponse(job, status));
    }

    /// <summary>
    /// Тиха перевірка після збереження: перевіряє місяці збережених комірок (як <c>POST …/validate</c> на кожен), і в тій самій
    /// відповіді — стан таблиць, стан розрахунку і, для документа «рік», річний результат перевірки. Право — як у
    /// <c>validate</c>.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="request">Період екрана, місяці перевірки, чи документ «рік».</param>
    /// <param name="clock">Годинник (момент прогону).</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{id:long}/revalidate")]
    [EnableRateLimiting(DocumentValidateRateLimitPolicy.PolicyName)]
    [ProducesResponseType<RevalidateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Revalidate(
        long id,
        [FromBody] RevalidateRequest request,
        [FromServices] Ecr.Domain.Abstractions.IClock clock,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var anchor = PeriodKey.Parse(request.PeriodKey);
        var months = (request.Months is { Count: > 0 } asked ? asked : [request.PeriodKey])
            .Distinct()
            .Order()
            .Take(MaxMonths)
            .Select(PeriodKey.Parse)
            .ToList();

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

        var tables = await tableStatus.HandleAsync(id, anchor.Value, ct).ConfigureAwait(false);
        var status = await calcStatus.HandleAsync(id, anchor.Value, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(new RevalidateResponse(validations, year, tables, status));
    }

    private static bool IsPending(JobStatus job)
        => job.State is "Queued" or "Running" || string.Equals(job.EffectiveState, "FannedOut", StringComparison.Ordinal);
}

/// <summary>Кінець перерахунку правки (<c>GET …/jobs/{jobId}/settle</c>).</summary>
/// <param name="Job">Стан задачі — той самий, що <c>GET /jobs/{jobId}</c>.</param>
/// <param name="CalcStatus">Стан розрахунку документа за період — той самий, що <c>calc-status</c>, прочитаний після задачі.</param>
public sealed record JobSettleResponse(JobStatus Job, DocumentCalcStatusDto CalcStatus);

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
