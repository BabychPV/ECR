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
            return await EnqueueOrThrowAsync(jobs, log, requestedAt, projectId, formulaTables, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogFailed(log, ex, projectId);

            return null;
        }
    }

    /// <summary>
    /// Queues the documents whose rows the migration removed, added or restored: one job of the project that asks for them
    /// (<see cref="EnqueueProjectMonthsAsync"/>), with the in-memory queue one job per document and set of months
    /// (<see cref="RequestMonthsAsync"/>). Never throws.
    /// </summary>
    /// <param name="jobs">Queue.</param>
    /// <param name="trigger">Recalculation trigger.</param>
    /// <param name="log">Logger.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="targets">Document and period pairs with changed rows.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task EnqueueRowChangesAsync(
        IBackgroundJobScheduler jobs, ICalculationTrigger trigger, ILogger log, int projectId,
        IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(targets);

        try
        {
            var queued = jobs.EnlistsInCallerTransaction
                ? await EnqueueProjectMonthsAsync(jobs, projectId, targets, ct).ConfigureAwait(false)
                : await RequestMonthsAsync(trigger, targets, ct).ConfigureAwait(false);
            LogRowsQueued(log, projectId, targets.Count, queued);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogFailed(log, ex, projectId);
        }
    }

    /// <summary>
    /// Writes one job that will ask for these months (<see cref="IProjectMonthsRecalculationJob"/>): the same number of commands for
    /// one document and for hundreds. Only for the queue in the database: the in-memory queue keeps no payload where
    /// <see cref="ISourceCascadePendingGate"/> could read which documents wait.
    /// </summary>
    /// <param name="jobs">Queue.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="targets">Document and period pairs; duplicates are merged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sourceMonths">What <see cref="RequestMonthsAsync"/> is told by that job.</param>
    /// <returns>Number of jobs: one per <see cref="ProjectMonthsRecalculationRequest.MaxDocuments"/> documents.</returns>
    public static async Task<int> EnqueueProjectMonthsAsync(
        IBackgroundJobScheduler jobs, int projectId, IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct,
        IReadOnlyList<int>? sourceMonths = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        var requests = ProjectMonthsRecalculationRequest.Of(projectId, targets, sourceMonths);
        foreach (var request in requests)
        {
            await jobs.EnqueueCoalescedDelayedAsync<IProjectMonthsRecalculationJob>(
                    ProjectMonthsRecalculationTarget.Of(request), request, TimeSpan.Zero, ct, createdByUserId: null)
                .ConfigureAwait(false);
        }

        return requests.Count;
    }

    /// <summary>
    /// Requests one job per document and set of months of a year, as the recalculation after a methodology publish does
    /// (<see cref="ICalculationTrigger.RequestSourceCascadeAsync"/>); a document with one month keeps its usual automatic job. The
    /// trigger skips what may not be recalculated: a period that is not open yet or is closed outside the project window, an
    /// archived project, a document with every sheet approved.
    /// </summary>
    /// <param name="trigger">Recalculation trigger.</param>
    /// <param name="targets">Document and period pairs; duplicates are merged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sourceMonths">
    /// F217: the months of the pages a number was taken from, for a document with one month; 0 - none. <c>null</c> - not known: the documents that
    /// read this one are asked for the whole year.
    /// </param>
    /// <returns>Number of requested jobs.</returns>
    /// <remarks>
    /// The origin is a changed setting: the numbers are missing since the document has another template version, and a chain that already
    /// runs has read the old one. The in-memory queue (Development) does not merge months: there it is one job per month, as before.
    /// </remarks>
    public static async Task<int> RequestMonthsAsync(
        ICalculationTrigger trigger, IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct, IReadOnlyList<int>? sourceMonths = null)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(targets);

        var byYear = targets.Distinct()
            .GroupBy(t => (t.DocumentId, t.PeriodKey.Year))
            .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
            .ToList();
        List<CalculationTarget> several = [.. byYear.Where(g => g.Count() > 1).SelectMany(g => g)];
        var jobs = several.Count == 0
            ? 0
            : (await trigger.RequestSourceCascadesAsync(several, FirstHop, CascadeOrigins.SettingsChanged, ct).ConfigureAwait(false))
                .Count(queued => queued.JobId is not null);

        List<CalculationTarget> single = [.. byYear.Where(g => g.Count() == 1).Select(g => g.Single())];
        if (single.Count == 0)
        {
            return jobs;
        }

        var asked = sourceMonths is null
            ? await trigger.RequestManyAsync(single, CascadeOrigins.SettingsChanged, ct).ConfigureAwait(false)
            : await trigger.RequestManyAsync(single, sourceMonths, CascadeOrigins.SettingsChanged, ct).ConfigureAwait(false);
        return jobs + asked.Count;
    }

    /// <summary>The first link of the source chain, like a registry change or a methodology publish.</summary>
    private const int FirstHop = 1;

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId} version migration: rows changed in {Targets} document periods; {Queued} recalculations enqueued.")]
    private static partial void LogRowsQueued(ILogger log, int projectId, int targets, int queued);

    /// <summary>
    /// The same enqueue, but a failure throws: the recalculation intent (integ-recalc-self-heal, <c>RecalcIntents</c>) is then
    /// retried by the outbox dispatcher instead of being lost.
    /// </summary>
    /// <param name="jobs">Scheduler.</param>
    /// <param name="log">Logger.</param>
    /// <param name="requestedAt">When the migration committed.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="formulaTables">Tables with added/changed formulas (for the log).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Job id.</returns>
    public static async Task<string> EnqueueOrThrowAsync(
        IBackgroundJobScheduler jobs, ILogger log, DateTime requestedAt, int projectId, int formulaTables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(log);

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId} version migration: formulas added/changed in tables: {Tables}; recalculation {JobId} enqueued.")]
    private static partial void LogQueued(ILogger log, int projectId, int tables, string jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Project {ProjectId} version migration: post-migration recalculation not enqueued; manual 'Recalculate' is required.")]
    private static partial void LogFailed(ILogger log, Exception ex, int projectId);
}
