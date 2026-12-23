using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>✎ integ-calc-subject: задача прогону суб'єкта розрахунку за період (кнопка «Перерахувати», L3 — авто).</summary>
/// <remarks>Хто запустив — у завданні (<see cref="CalcSubjectRunRequest.UserId"/>); права перевірено при постановці.</remarks>
public sealed class CalcSubjectRunJob(RunCalcSubjectHandler handler) : ICalcSubjectRunJob
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = Parse(payload);

        // ✎ integ-recalc-coalesce (D1, п. 5): метадані розрахунку й опис шаблону-джерела — раз на ЦЕ виконання (як RecalculationJob),
        // а не на кожну прив'язку × період. Дані (комірки, результати) читаються щоразу.
        using var jobCache = CalculationJobCache.Begin();
        await progress.ReportAsync(0, null, ct).ConfigureAwait(false);
        CalcSubjectRunResult result;
        try
        {
            result = await handler
                .RunAsync(request.SubjectId, request.PeriodKey, request.UserId, ct)
                .ConfigureAwait(false);
        }
        catch (BusinessRuleException refusal) when (request.UserId is null && CalcSubjectWindowGuard.IsRunRefusal(refusal))
        {
            // ✎ project-window (рішення власника 14.12): автоматичний запуск (прохід перерахунку, синхронізація за розкладом)
            // у місяці, чиє вікно проєкту закрилось між постановкою й виконанням, — не збій: прогону немає, чинні числа місяця
            // лишаються, у журналі задачі — пропуск із причиною. Запуск людиною відмовляє як звичайно (задача Failed з текстом).
            await progress.ReportAsync(100, SkippedWindowClosedMessage(request, refusal), ct).ConfigureAwait(false);
            return;
        }

        await progress.ReportAsync(100, ProgressMessage(result), ct).ConfigureAwait(false);
    }

    /// <summary>Запис журналу задачі про пропущений автоматичний запуск: вікно проєкту-власника місяця закрите.</summary>
    /// <param name="request">Завдання.</param>
    /// <param name="refusal">Відмова запуску (<see cref="CalcSubjectWindowGuard.RunKey"/> чи <see cref="CalcSubjectWindowGuard.RunArchivedKey"/>).</param>
    public static string SkippedWindowClosedMessage(CalcSubjectRunRequest request, BusinessRuleException refusal)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(refusal);
        var project = refusal.Details is { } details && details.TryGetValue("projectCode", out var code) ? code as string : null;

        // ✎ integ-recalc-self-heal: the window may also close during the run; that run exists (Failed), only its results are dropped.
        var outcome = refusal.Details is { } all && all.TryGetValue(CalcSubjectWindowGuard.RefusedRunDetail, out var run)
            ? $"results of run {run} were not written"
            : "no run was started";
        if (CalcSubjectWindowGuard.IsOutsideProjectsRefusal(refusal))
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"skipped: the month is in no linked project (period {request.PeriodKey}); {outcome}");
        }

        var reason = CalcSubjectWindowGuard.IsRunArchivedRefusal(refusal) ? "project archived" : "project window closed";
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"skipped: {reason} (period {request.PeriodKey}, project {project ?? "?"}); {outcome}");
    }

    /// <summary>Межа <c>JobProgress.Message</c> (<c>nvarchar(400)</c>): довше повідомлення валило б задачу ПІСЛЯ записаного прогону.</summary>
    public const int MaxProgressMessageLength = 400;

    /// <summary>
    /// Підсумок прогону для журналу задачі: лічильники й до 5 відхилених рядків (ключ, причина), обрізано до
    /// <see cref="MaxProgressMessageLength"/>. Повний перелік — у підсумку прогону (<c>CalculationRun.ModulesProfileJson</c>).
    /// </summary>
    /// <param name="result">Результат прогону.</param>
    public static string ProgressMessage(CalcSubjectRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var message = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"run {result.RunId}: {result.SourceRows} rows, {result.ResultRows} results, "
                + $"{result.RowsWithoutVersion} without version, {result.RowsWithErrors} with errors, {result.RowsRejected} rejected")
            + (result.Warning is { } warning ? "; WARNING " + warning : string.Empty)
            + string.Concat(result.Rejections.Take(5).Select(r => $"; rejected {r.RowKey}: {r.Reason}"));
        return message.Length <= MaxProgressMessageLength ? message : message[..(MaxProgressMessageLength - 1)] + "…";
    }

    private static CalcSubjectRunRequest Parse(object? payload)
    {
        if (payload is CalcSubjectRunRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);
        return JsonSerializer.Deserialize<CalcSubjectRunRequest>(json, PayloadOptions)
               ?? throw new InvalidOperationException("Calculation run job cannot be parsed: unknown payload shape.");
    }
}

/// <summary>
/// ✎ PERF-1 (аудит calc-perf): задача прогону ПОТОКУ (<see cref="ICalcSubjectStreamRunJob"/>) — той самий прогін, що
/// <see cref="CalcSubjectRunJob"/>, але в лейні <c>recalc</c>: під стелею важких перерахунків і в пулі воркера.
/// </summary>
/// <remarks>
/// ⛔ Окремий клас, а не другий маркер на <see cref="CalcSubjectRunJob"/>: межа Quartz (<see cref="QuartzJobTypeLimiter"/>) і
/// лейн питають <see cref="JobLaneMap.Of(Type)"/> за типом ЕКЗЕМПЛЯРА — клас з обома маркерами потрапив би в лейн recalc і
/// для суб'єкта без потоку, якого воркер виконати не може (адаптерів джерел там немає).
/// </remarks>
public sealed class CalcSubjectStreamRunJob(RunCalcSubjectHandler handler) : ICalcSubjectStreamRunJob
{
    /// <inheritdoc />
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        => new CalcSubjectRunJob(handler).ExecuteAsync(payload, progress, ct);
}
