// src/Ecr.Application/Projects/Rollover/ProjectRolloverRunner.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Рядок підсумку прогону.</summary>
/// <param name="ProjectId">Попередник.</param>
/// <param name="Code">Код попередника.</param>
/// <param name="TargetYear">Рік наступника.</param>
/// <param name="SuccessorProjectId">Наступник, якщо є.</param>
/// <param name="SuccessorCode">Код наступника (або зайнятий код).</param>
/// <param name="Rows">Для події «дані PI без активного проєкту» — кількість рядків; інакше 0.</param>
public sealed record ProjectRolloverRunItem(
    int ProjectId, string Code, int TargetYear, int? SuccessorProjectId = null, string? SuccessorCode = null, int Rows = 0);

/// <summary>Збій одного проєкту (решта прогону триває).</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Error">Виняток.</param>
public sealed record ProjectRolloverRunError(int ProjectId, string Code, Exception Error);

/// <summary>Підсумок одного прогону завдання переходу року.</summary>
/// <param name="Defaults">Чинні системні типові.</param>
/// <param name="Created">Створені чернетки.</param>
/// <param name="ManualExists">Проєкт на той рік уже є вручну (той самий попередник або зайнятий код).</param>
/// <param name="Refused">Детерміновані відмови (код не за правилом) — записані станом <c>Failed</c>.</param>
/// <param name="Reminders">Нагадування про неактивовані чернетки (позначено <c>RemindedAt</c>).</param>
/// <param name="Unowned">Рік наступника почався, активного наступника немає, а рядки потоків за цей рік є.</param>
/// <param name="PartitionWarnings">Чернетку створено, але меж партицій на рік після неї бракує.</param>
/// <param name="Errors">Збої (без запису стану — наступний прогін повторить).</param>
public sealed record ProjectRolloverRunSummary(
    ProjectRolloverDefaults Defaults,
    IReadOnlyList<ProjectRolloverRunItem> Created,
    IReadOnlyList<ProjectRolloverRunItem> ManualExists,
    IReadOnlyList<ProjectRolloverRunItem> Refused,
    IReadOnlyList<ProjectRolloverRunItem> Reminders,
    IReadOnlyList<ProjectRolloverRunItem> Unowned,
    IReadOnlyList<ProjectRolloverRunItem> PartitionWarnings,
    IReadOnlyList<ProjectRolloverRunError> Errors);

/// <summary>
/// ✎ project-window (етап 5b, §8.3): один прогін завдання переходу року — без знання про чергу й журнал обслуговування
/// (їх тримає <c>ProjectRolloverJob</c>). Виконавець — система (<see cref="ProjectRolloverActor"/> без користувача).
/// </summary>
/// <remarks>
/// <para>
/// Створення: активний проєкт на один календарний рік без рядка <c>doc.ProjectRollover</c>, перехід для нього увімкнено
/// (колонка проєкту, <c>null</c> — як у системі), і сьогодні — у поясі майданчика — у проміжку
/// <c>[PeriodEnd − N; PeriodEnd]</c>. ⚠ Після кінця року чернетка сама вже не створюється (лишається дія «створити»):
/// інакше перший прогін після оновлення завів би чернетки для давно завершених, але не архівованих років.
/// </para>
/// <para>
/// Ідемпотентність: рядок переходу з'являється в тій самій транзакції, що й наступник (фабрика), а кандидат — лише проєкт
/// без рядка; видалена чернетка (<c>DeletedByUser</c>) рядок має, тож знову не створюється. Гонку двох екземплярів
/// розводить замок рядка попередника у фабриці: другий отримує <c>SuccessorExists</c> і нічого не пише.
/// </para>
/// </remarks>
public sealed class ProjectRolloverRunner(
    IProjectRolloverStore store,
    IProjectWindowStore settings,
    ProjectSuccessorFactory factory,
    IUnitOfWork uow,
    IClock clock,

    // ✎ project-window (етап 6): лист-нагадування в транзакції позначки `RemindedAt`; `null` — без листів.
    ProjectRolloverNotifier? notifier = null)
{
    /// <summary>Кореляція записів журналу, зроблених завданням.</summary>
    public const string CorrelationId = "project-rollover";

    /// <summary>Чи настав час створювати чернетку: сьогодні в поясі майданчика — у <c>[PeriodEnd − N; PeriodEnd]</c>.</summary>
    /// <param name="periodEnd">Останній день року проєкту.</param>
    /// <param name="leadDays">N.</param>
    /// <param name="utcNow">Зараз (UTC).</param>
    /// <param name="timeZoneId">Пояс майданчика.</param>
    public static bool IsDue(DateOnly periodEnd, int leadDays, DateTime utcNow, string? timeZoneId)
    {
        var today = Today(utcNow, timeZoneId);
        return today >= periodEnd.AddDays(-leadDays) && today <= periodEnd;
    }

    /// <summary>Чи час нагадати: до 1 січня року наступника лишилось не більше K днів (або він уже настав).</summary>
    /// <param name="targetYear">Рік наступника.</param>
    /// <param name="reminderDays">K.</param>
    /// <param name="utcNow">Зараз (UTC).</param>
    /// <param name="timeZoneId">Пояс майданчика.</param>
    public static bool IsReminderDue(int targetYear, int reminderDays, DateTime utcNow, string? timeZoneId)
        => Today(utcNow, timeZoneId) >= new DateOnly(targetYear, 1, 1).AddDays(-reminderDays);

    /// <summary>Чи почався рік наступника в поясі майданчика.</summary>
    /// <param name="targetYear">Рік наступника.</param>
    /// <param name="utcNow">Зараз (UTC).</param>
    /// <param name="timeZoneId">Пояс майданчика.</param>
    public static bool HasYearStarted(int targetYear, DateTime utcNow, string? timeZoneId)
        => Today(utcNow, timeZoneId) >= new DateOnly(targetYear, 1, 1);

    /// <summary>Один прогін.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<ProjectRolloverRunSummary> RunAsync(CancellationToken ct)
    {
        var defaults = await ProjectRolloverSettings.ReadAsync(settings, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var created = new List<ProjectRolloverRunItem>();
        var manual = new List<ProjectRolloverRunItem>();
        var refused = new List<ProjectRolloverRunItem>();
        var reminders = new List<ProjectRolloverRunItem>();
        var unowned = new List<ProjectRolloverRunItem>();
        var partitions = new List<ProjectRolloverRunItem>();
        var errors = new List<ProjectRolloverRunError>();

        foreach (var candidate in await store.ListCandidatesAsync(ct).ConfigureAwait(false))
        {
            var targetYear = candidate.PeriodEnd.Year + 1;
            try
            {
                // ⚠ У try: невідомий пояс майданчика одного проєкту — його збій, а не всього прогону.
                if (!ProjectRolloverNaming.IsSingleCalendarYear(candidate.PeriodStart, candidate.PeriodEnd)
                    || !(candidate.RolloverEnabled ?? defaults.Enabled)
                    || !IsDue(candidate.PeriodEnd, candidate.RolloverLeadDays ?? defaults.LeadDays, now, candidate.TimeZoneId))
                {
                    continue;
                }

                var result = await factory
                    .CreateAsync(candidate.Id, null, new ProjectRolloverActor(null, CorrelationId), ct)
                    .ConfigureAwait(false);
                var item = new ProjectRolloverRunItem(
                    candidate.Id, candidate.Code, targetYear, result.SuccessorProjectId, result.Code);
                switch (result.Outcome)
                {
                    case ProjectSuccessorOutcome.Created:
                        created.Add(item);

                        // ⚠ Запас партицій на рік ПІСЛЯ наступника (Y+2): попередження, не відмова — чернетка даних не має.
                        if (await store.HasPartitionBoundaryAsync(((targetYear + 1) * 100) + 1, ct).ConfigureAwait(false) == false)
                        {
                            partitions.Add(item);
                        }

                        break;
                    case ProjectSuccessorOutcome.SuccessorExists:
                        if (await RecordAsync(candidate.Id, targetYear, ProjectRolloverStatus.ManualExists, ProjectRolloverMessage.ManualExists(), ct).ConfigureAwait(false))
                        {
                            manual.Add(item);
                        }

                        break;
                    case ProjectSuccessorOutcome.CodeTaken:
                        if (await RecordAsync(candidate.Id, targetYear, ProjectRolloverStatus.ManualExists, ProjectRolloverMessage.CodeTaken(result.Code), ct).ConfigureAwait(false))
                        {
                            manual.Add(item);
                        }

                        break;
                    case ProjectSuccessorOutcome.YearArchived:
                        if (await RecordAsync(candidate.Id, targetYear, ProjectRolloverStatus.Failed, $"Year {targetYear} is already moved to the archive", ct).ConfigureAwait(false))
                        {
                            refused.Add(item);
                        }

                        break;
                    case ProjectSuccessorOutcome.CodeInvalid:
                        if (await RecordAsync(candidate.Id, targetYear, ProjectRolloverStatus.Failed, ProjectRolloverMessage.CodeInvalid(result.Code), ct).ConfigureAwait(false))
                        {
                            refused.Add(item);
                        }

                        break;
                    case ProjectSuccessorOutcome.MonthColumnsNeedMonths:
                        if (await RecordAsync(
                                candidate.Id, targetYear, ProjectRolloverStatus.Failed,
                                ProjectRolloverMessage.MonthColumnsNeedMonths(result.Misfit!), ct).ConfigureAwait(false))
                        {
                            refused.Add(item);
                        }

                        break;
                    default:
                        // NotFound / NotSingleYear: проєкт змінився між читанням і замком — наступний прогін розбереться.
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                store.DiscardChanges();
                errors.Add(new ProjectRolloverRunError(candidate.Id, candidate.Code, ex));
            }
        }

        foreach (var pending in await store.ListPendingAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var draft = pending.Successor is { Status: ProjectStatus.Draft };
                if (draft && pending is { Status: ProjectRolloverStatus.Created, RemindedAt: null }
                    && IsReminderDue(pending.TargetYear, defaults.ReminderDays, now, pending.TimeZoneId)
                    && await RemindAsync(pending, now, ct).ConfigureAwait(false))
                {
                    reminders.Add(new ProjectRolloverRunItem(
                        pending.PredecessorProjectId, pending.PredecessorCode, pending.TargetYear,
                        pending.Successor!.Id, pending.Successor.Code));
                }

                // «Дані PI без активного проєкту»: рік наступника почався, а наступника немає або він досі чернетка.
                if ((pending.Successor is null || draft) && HasYearStarted(pending.TargetYear, now, pending.TimeZoneId))
                {
                    var rows = await store
                        .CountUnownedStreamRowsAsync(pending.PredecessorProjectId, pending.TargetYear, ct)
                        .ConfigureAwait(false);
                    if (rows > 0)
                    {
                        unowned.Add(new ProjectRolloverRunItem(
                            pending.PredecessorProjectId, pending.PredecessorCode, pending.TargetYear,
                            pending.Successor?.Id, pending.Successor?.Code, rows));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                store.DiscardChanges();
                errors.Add(new ProjectRolloverRunError(pending.PredecessorProjectId, pending.PredecessorCode, ex));
            }
        }

        return new ProjectRolloverRunSummary(defaults, created, manual, refused, reminders, unowned, partitions, errors);
    }

    private static DateOnly Today(DateTime utcNow, string? timeZoneId)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), SiteTimeZone.Create(timeZoneId).ToTimeZoneInfo()));

    /// <summary>Рядок переходу без наступника — під замком попередника; уже є рядок (інший екземпляр) — нічого.</summary>
    private async Task<bool> RecordAsync(
        int predecessorId, int targetYear, ProjectRolloverStatus status, string message, CancellationToken ct)
    {
        var recorded = false;
        await uow.ExecuteInTransactionAsync(async token =>
        {
            recorded = false;
            if (!await store.LockPredecessorAsync(predecessorId, token).ConfigureAwait(false)
                || await store.FindAsync(predecessorId, token).ConfigureAwait(false) is not null)
            {
                return;
            }

            var rollover = new ProjectRollover(predecessorId, (short)targetYear, clock.UtcNow);
            rollover.MarkWithoutSuccessor(status, clock.UtcNow, message);
            store.Add(rollover);
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
            recorded = true;
        }, ct).ConfigureAwait(false);

        return recorded;
    }

    /// <remarks>
    /// ⛔ Етап 6: лист — лише коли позначка <c>RemindedAt</c> ставиться саме зараз (<c>MarkReminded</c> = <c>true</c>), і в
    /// тій самій транзакції. Рядок, нагаданий раніше (зокрема до етапу 6, коли нагадування йшло лише в журнал), листа
    /// вже не дає — повтору немає.
    /// </remarks>
    private async Task<bool> RemindAsync(ProjectRolloverPending pending, DateTime now, CancellationToken ct)
    {
        var predecessorId = pending.PredecessorProjectId;
        var reminded = false;
        await uow.ExecuteInTransactionAsync(async token =>
        {
            reminded = false;
            if (!await store.LockPredecessorAsync(predecessorId, token).ConfigureAwait(false)
                || await store.FindAsync(predecessorId, token).ConfigureAwait(false) is not { } rollover
                || !rollover.MarkReminded(now))
            {
                return;
            }

            if (notifier is not null && pending.Successor is { } successor)
            {
                await notifier
                    .ReminderAsync(predecessorId, pending.PredecessorCode, successor.Id, successor.Code, pending.TargetYear, token)
                    .ConfigureAwait(false);
            }

            await uow.SaveChangesAsync(token).ConfigureAwait(false);
            reminded = true;
        }, ct).ConfigureAwait(false);

        return reminded;
    }
}
