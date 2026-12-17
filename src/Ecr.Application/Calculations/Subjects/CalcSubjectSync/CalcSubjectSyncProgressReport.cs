// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/CalcSubjectSyncProgressReport.cs
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ all1217-pi-data-flow (дефект людини 17.12, потік зовнішніх розрахунків на live): контракт ПРОГРЕСУ синку потоку в
/// <c>itg.JobProgress</c> — відсоток + ключ каталогу з параметрами (не літерал), щоб панель потоку показувала «місяць 3 з 12,
/// 420 рядків», а не нескінченний спінер з <c>Percent=0, Message=NULL</c>.
/// </summary>
/// <remarks>
/// Пише задача синку (<c>CalcSubjectSyncJob</c>) і читання джерела по шматках (<see cref="SyncChunks"/>): один виклик
/// <see cref="StepAsync"/> на початку кожного шматка. Клієнт читає вже розв'язаний текст (<c>GET /api/v1/jobs/{id}</c>,
/// <c>JobProgressMessageResolver</c>) і відсоток.
/// <list type="bullet">
/// <item><see cref="StartingKey"/> — 0 %, задача взялась, джерело ще не відповіло;</item>
/// <item><see cref="StepKey"/> — <c>{step}</c> з <c>{steps}</c>, <c>{period}</c> (yyyy-MM шматка), <c>{rows}</c> прочитано досі;
/// відсоток = частка ЗАВЕРШЕНИХ шматків, не більше 99 (100 — лише підсумок задачі).</item>
/// </list>
/// </remarks>
public static class CalcSubjectSyncProgressReport
{
    /// <summary>Задача взялась, джерело ще не відповіло.</summary>
    public const string StartingKey = "jobs.calcSubjectSync.starting";

    /// <summary>Шматок <c>{step}</c> з <c>{steps}</c> (<c>{period}</c>), прочитано <c>{rows}</c> рядків.</summary>
    public const string StepKey = "jobs.calcSubjectSync.step";

    /// <summary>Чекає в черзі джерела: <c>{source}</c>, без позиції.</summary>
    public const string WaitingKey = "jobs.calcSubjectSync.waiting";

    /// <summary>Чекає в черзі джерела: <c>{source}</c>, попереду <c>{ahead}</c>.</summary>
    public const string WaitingAheadKey = "jobs.calcSubjectSync.waitingAhead";

    /// <summary>
    /// Синк чекає своєї черги до джерела (ворота джерела, ДО входу) — 0 % і «чекає джерело {source} (попереду N)», а не
    /// «виконується 0 %» (людина 17.12: «8 хв на 0 %»). Кличе той, хто входить у ворота, — перед <c>EnterAsync</c>.
    /// </summary>
    /// <param name="progress">Канал прогресу задачі.</param>
    /// <param name="source">Код джерела.</param>
    /// <param name="ahead">Скільки синків попереду; <c>null</c> — невідомо.</param>
    /// <param name="ct">Скасування.</param>
    public static Task WaitingAsync(IJobProgress progress, string source, int? ahead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = source };
        if (ahead is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            parameters["ahead"] = count.ToString(CultureInfo.InvariantCulture);
        }

        return progress.ReportKeyAsync(0, ahead is null ? WaitingKey : WaitingAheadKey, parameters, ct);
    }

    /// <summary>Старт: 0 % і ключ «починаємо читати джерело».</summary>
    public static Task StartingAsync(IJobProgress progress, CancellationToken ct)
        => progress.ReportKeyAsync(0, StartingKey, ct);

    /// <summary>Початок шматка <paramref name="step"/> (від 1) з <paramref name="steps"/>.</summary>
    /// <param name="progress">Канал прогресу задачі.</param>
    /// <param name="step">Номер шматка від 1.</param>
    /// <param name="steps">Скільки шматків усього (≥ 1).</param>
    /// <param name="rowsSoFar">Скільки рядків джерела прочитано в попередніх шматках.</param>
    /// <param name="periodStartUtc">Початок шматка (UTC); показується як <c>yyyy-MM</c>.</param>
    /// <param name="ct">Скасування.</param>
    public static Task StepAsync(
        IJobProgress progress, int step, int steps, long rowsSoFar, DateTime periodStartUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentOutOfRangeException.ThrowIfLessThan(steps, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(step, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(step, steps);
        ArgumentOutOfRangeException.ThrowIfNegative(rowsSoFar);

        return progress.ReportKeyAsync(
            Percent(step, steps),
            StepKey,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["step"] = step.ToString(CultureInfo.InvariantCulture),
                ["steps"] = steps.ToString(CultureInfo.InvariantCulture),
                ["period"] = periodStartUtc.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                ["rows"] = rowsSoFar.ToString(CultureInfo.InvariantCulture),
            },
            ct);
    }

    /// <summary>Частка завершених шматків перед шматком <paramref name="step"/>: 0…99.</summary>
    public static int Percent(int step, int steps) => Math.Min(99, (step - 1) * 100 / Math.Max(1, steps));
}
