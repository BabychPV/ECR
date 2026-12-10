using System.Globalization;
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

        await progress.ReportAsync(0, null, ct).ConfigureAwait(false);
        var result = await sweep.RunAsync(ct).ConfigureAwait(false);
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"queued {result.Queued}, approved with changed composition {result.ApprovedChanged}, failed {result.Failed}, "
            + $"baseline stamps {result.Backfilled}, skipped after failed run {result.SkippedFailedSameStamp}");
        await progress.ReportAsync(100, message, ct).ConfigureAwait(false);

        if (result.FirstError is not null)
        {
            throw new InvalidOperationException(
                $"Перерахунок за зміною складу: не поставлено {result.Failed} період(ів); решту поставлено ({result.Queued}).",
                result.FirstError);
        }
    }
}
