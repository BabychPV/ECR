using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-flert-ui (AC-4): задача «перерахувати розрахунки-суб'єкти, чий склад газу змінився»
/// (<see cref="CalcSubjectCompositionSweep"/>). Ставиться розкладом кожні 10 хв (<c>RecurringScheduleService</c>; ловить будь-яку
/// правку довідника — екран складу газу, імпорт FLERT, редактор довідників) і одразу після правки на екрані складу газу
/// (<c>GasCompositionService</c>), щоб людина не чекала розкладу.
/// </summary>
/// <remarks>
/// Задача лише СТАВИТЬ прогони (<see cref="ICalcSubjectRunJob"/>, злиття за ціллю), а не рахує сама. Збій постановки —
/// задача <c>Failed</c> з причиною, решта вже поставлена.
/// </remarks>
public sealed class CalcSubjectCompositionJob(CalcSubjectCompositionSweep sweep) : ICalcSubjectCompositionJob
{
    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        // ✎ integ-recalc-coalesce (D1, п. 5): опис шаблону-джерела (SourceDocumentCompositionReader.PerJobAsync) — раз на ЦЕ виконання
        // проходу, а не на кожен суб'єкт × місяць (профіль: 15 читань / ~340k reads на одну правку HSE400). Дані — щоразу.
        using var jobCache = CalculationJobCache.Begin();
        await progress.ReportAsync(0, null, ct).ConfigureAwait(false);
        var result = await sweep.RunAsync(Parse(payload), ct).ConfigureAwait(false);
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"queued {result.Queued}, approved with changed composition {result.ApprovedChanged}, failed {result.Failed}, "
            + $"baseline stamps {result.Backfilled}, skipped after failed run {result.SkippedFailedSameStamp}");
        if (result.SkippedWindowClosed > 0)
        {
            // ✎ project-window (рішення власника 14.12): застарілі місяці, не поставлені через закрите вікно проєкту-власника.
            message += string.Create(CultureInfo.InvariantCulture, $", skipped: project window closed {result.SkippedWindowClosed}");
        }

        await progress.ReportAsync(100, message, ct).ConfigureAwait(false);

        if (result.FirstError is not null)
        {
            throw new InvalidOperationException(
                $"Recalculation on composition change: {result.Failed} period(s) not enqueued; the rest enqueued ({result.Queued}).",
                result.FirstError);
        }
    }

    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    private static CalcSubjectSweepScope? Parse(object? payload)
    {
        if (payload is null)
        {
            return null;
        }

        if (payload is CalcSubjectSweepScope typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);
        return JsonSerializer.Deserialize<CalcSubjectSweepScope>(json, PayloadOptions);
    }
}
