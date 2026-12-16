// src/Ecr.Application/Sources/SourceEntityActiveHandler.cs
using System.Globalization;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>
/// Вмикає або вимикає ОКРЕМУ сутність збору з інтерфейсу (fx-source-entity-active-toggle; людина 16.12: «чому в нас немає
/// цього функціоналу якщо він треба в UI»). Право — те саме, що редагує сутності: <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⚠ Вимкнена сутність: не збирається розкладом (тригер знімається з планувальника тут і не ставиться на старті), кнопкою
/// «Зібрати»/«Прочитати зараз» (<c>404 sourceEntity</c>), синком подій і довідника, синком потоку зовнішнього розрахунку,
/// підтягуванням вікна рядка; не рахується у прогалинах і збоях здоров'я джерел. Розклад у базі лишається як є — увімкнення
/// повертає його в планувальник. Без змін — без запису й без журналу (ідемпотентно). Запис і журнал — однією транзакцією;
/// планувальник — ПІСЛЯ неї, як у редагуванні розкладу (<see cref="CollectionScheduleApplier"/>).
/// </remarks>
public sealed class SetSourceEntityActiveHandler(
    ICollectionStore sources,
    ICollectionScheduleStore schedules,
    CollectionScheduleApplier applier,
    IBackgroundJobScheduler scheduler,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    ICalcSubjectSyncStore streams)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "SetSourceEntityActive";

    /// <summary>Причина: сутність вимкнено (розгортає клієнт, <c>structureChangeReason.ts</c>).</summary>
    public const string DeactivatedReasonKey = "integrationAudit.sourceEntityDeactivated";

    /// <summary>Причина: сутність увімкнено.</summary>
    public const string ActivatedReasonKey = "integrationAudit.sourceEntityActivated";

    /// <summary>Вмикає (<paramref name="isActive"/> = <c>true</c>) або вимикає сутність збору.</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="isActive">Новий стан.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає <c>Integration.Manage</c>.</exception>
    /// <exception cref="NotFoundException">Сутності немає.</exception>
    public async Task<SourceEntityDto> HandleAsync(int sourceEntityId, bool isActive, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct)
            .ConfigureAwait(false);

        var entity = await sources.FindSourceEntityAnyStateAsync(sourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {sourceEntityId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        if (entity.IsActive == isActive)
        {
            return SourceEntityDto.From(entity);
        }

        var before = IntegrationConfigAudit.Snapshot(entity);
        if (isActive)
        {
            entity.Activate();
        }
        else
        {
            entity.Deactivate();
        }

        var after = IntegrationConfigAudit.Snapshot(entity);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await sources.SaveSourceEntityAsync(entity, innerCt).ConfigureAwait(false);

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, sourceEntityId, AuditOperation,
                before, after,
                reason: IntegrationConfigAudit.Reason(isActive ? ActivatedReasonKey : DeactivatedReasonKey, ("entity", entity.Code)),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        if (!isActive)
        {
            await scheduler.UnscheduleAsync<ICollectionJob>(CollectionScheduleApplier.PayloadOf(sourceEntityId), ct).ConfigureAwait(false);
        }
        else if ((await schedules.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false))?.ScheduleId is { } scheduleId
                 && await schedules.FindAsync(scheduleId, ct).ConfigureAwait(false) is { } scheduled)
        {
            // Увімкнений розклад повертається в планувальник, вимкнений — лишається знятим (ApplyAsync робить обидва).
            await applier.ApplyAsync(scheduled.Schedule, ct).ConfigureAwait(false);
        }

        // Огляд #1280 (LOW): потоки зовнішніх розрахунків, що читають сутність, — так само: знімаються з вимкненням (інакше
        // кожен тик — ECR-CALC-0409) і повертаються за власним cron з увімкненням.
        foreach (var (subjectId, cron) in await streams.ListScheduledBySourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false))
        {
            var payload = new CalcSubjectSyncRequest(subjectId);
            if (!isActive)
            {
                await scheduler.UnscheduleAsync<ICalcSubjectSyncJob>(payload, ct).ConfigureAwait(false);
            }
            else if (scheduler.IsValidCron(cron, out _))
            {
                await scheduler.ScheduleAsync<ICalcSubjectSyncJob>(cron, payload, ct).ConfigureAwait(false);
            }
        }

        return SourceEntityDto.From(entity);
    }
}
