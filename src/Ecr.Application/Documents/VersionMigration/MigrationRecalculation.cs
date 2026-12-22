using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// LP-41: перерахунок проєкту після переносу на версію, що додала або змінила формули.
/// </summary>
/// <remarks>
/// ⛔ Викликається ПІСЛЯ коміту переносу: задача не мусить бачити вікно структури (409), а виняток тут дав би
/// клієнтові 500 при вже комітнутому переносі — тому збій лише в журнал (кнопка «Перерахувати» лишається).
/// <para>
/// ⚠ Саме <see cref="IRecalculationJob"/> на проєкт (<c>PeriodKey = null</c>, <c>DocumentId</c> відсутній →
/// розклад на документи, <c>RecalculationJob.FanOutAsync</c>), а не <c>RunCalculationHandler</c>: той кидає
/// відмову, коли серед періодів є закритий. Закриті й подані періоди відсіює сама задача
/// (<c>ScopePeriodsAsync</c>, ФВ-9.7/9.17) — їхні нові колонки лишаються порожніми, що правильно.
/// </para>
/// <para>
/// ⚠ <c>EnqueueCoalescedAsync</c>, не <c>EnqueueExclusiveAsync</c>: витіснення перервало б перерахунок, що
/// вже йде (нічний, ручний). Повторний перенос, поки задача в черзі, зливається. Автор — <c>null</c>: системна
/// задача (як <c>CalculationTrigger</c>), людина-ініціатор лишається в аудиті переносу.
/// </para>
/// </remarks>
public static partial class MigrationRecalculation
{
    /// <summary>Ціль злиття перерахунку проєкту після переносу (рівень проєкту, не документа).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <returns>Ключ цілі.</returns>
    public static string TargetOf(int projectId)
        => string.Create(CultureInfo.InvariantCulture, $"project{projectId}-migrate-recalc");

    /// <summary>Ставить один перерахунок проєкту; ніколи не кидає.</summary>
    /// <param name="jobs">Планувальник.</param>
    /// <param name="log">Журнал.</param>
    /// <param name="requestedAt">Момент запиту.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="formulaTables">Скільки таблиць додали/змінили формули (для журналу).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі; <c>null</c> — не поставлено (збій).</returns>
    public static async Task<string?> EnqueueAsync(
        IBackgroundJobScheduler jobs, ILogger log, DateTime requestedAt, int projectId, int formulaTables,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(log);

        try
        {
            var jobId = await jobs
                .EnqueueCoalescedAsync<IRecalculationJob>(
                    TargetOf(projectId),
                    new
                    {
                        projectId,
                        periodKey = (int?)null,
                        triggeredByUserId = (int?)null,
                        requestedAt,
                    },
                    ct,
                    createdByUserId: null)
                .ConfigureAwait(false);
            LogQueued(log, projectId, formulaTables, jobId);

            return jobId;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogFailed(log, ex, projectId);

            return null;
        }
    }

    /// <summary>
    /// Queues the documents whose rows the migration removed, added or restored: one coalesced job per document and period
    /// (<see cref="ICalculationTrigger.RequestManyAsync"/>). The trigger skips what may not be recalculated: a period that is not
    /// open yet or is closed outside the project window, an archived project, a document with every sheet approved. Never throws.
    /// </summary>
    /// <param name="trigger">Recalculation trigger.</param>
    /// <param name="log">Logger.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="targets">Document and period pairs with changed rows.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task EnqueueRowChangesAsync(
        ICalculationTrigger trigger, ILogger log, int projectId, IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(targets);

        try
        {
            var queued = await trigger.RequestManyAsync(targets, ct).ConfigureAwait(false);
            LogRowsQueued(log, projectId, targets.Count, queued.Count);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogFailed(log, ex, projectId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId} version migration: rows changed in {Targets} document periods; {Queued} recalculations enqueued.")]
    private static partial void LogRowsQueued(ILogger log, int projectId, int targets, int queued);

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId} version migration: formulas added/changed in tables: {Tables}; recalculation {JobId} enqueued.")]
    private static partial void LogQueued(ILogger log, int projectId, int tables, string jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Project {ProjectId} version migration: post-migration recalculation not enqueued; manual 'Recalculate' is required.")]
    private static partial void LogFailed(ILogger log, Exception ex, int projectId);
}
