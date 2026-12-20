// src/Ecr.Application/Calculations/Subjects/ReopenCalcSubjectPeriodHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>Запит повернення погодженого місяця в роботу.</summary>
/// <param name="Reason">Причина; обов'язкова.</param>
public sealed record ReopenCalcSubjectPeriodRequest(string? Reason);

/// <summary>
/// ✎ project-window (план 12.12, етап 4, §7.6; рішення 10-A): повернення погодженого місяця потоку в роботу
/// (<c>POST /calc-subjects/{id}/periods/{key}/reopen</c>) — окреме право, обов'язкова причина, журнал.
/// </summary>
/// <remarks>
/// ⛔ Відмова, якщо проєкт-власник місяця (<see cref="StreamOwner.OwnerOf"/>: єдина прив'язка, у дати проєкту якої потрапляє
/// перший день місяця) поза своїм вікном (<see cref="IProjectWindowResolver"/>), архівний або архівується. Місяць без
/// єдиного власника теж відмовляє: перевірити вікно немає на чому.
/// <para>
/// Перехід Approved → Open — під блокуванням рядка періоду, тією самою транзакцією, що й запис у журнал структурних змін
/// (<c>aud.StructureChange</c>: <c>CalcSubjectPeriod</c> / <c>Reopen</c>, причина, хто й коли погоджував).
/// </para>
/// <para>⚠ Відкладені зміни джерела застосовує наступна синхронізація потоку — ця дія її не ставить.</para>
/// </remarks>
public sealed class ReopenCalcSubjectPeriodHandler(
    ICalcSubjectStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Право повернення погодженого місяця в роботу (глобальне).</summary>
    public const string Permission = "Calculation.ReopenSubjectPeriod";

    /// <summary>Тип сутності в журналі структурних змін.</summary>
    public const string AuditEntityType = "CalcSubjectPeriod";

    /// <summary>Операція в журналі.</summary>
    public const string AuditOperation = "Reopen";

    /// <summary>Ключ: причина обов'язкова.</summary>
    public const string ReasonRequiredKey = "err.ECR-REQ-0422.calcSubjectReopenReasonRequired";

    /// <summary>Ключ: період не погоджено — повертати нічого.</summary>
    public const string NotApprovedKey = "err.ECR-CALC-0409.calcSubjectPeriodNotApproved";

    /// <summary>Ключ: місяць не має єдиного проєкту-власника.</summary>
    public const string NoOwnerKey = "err.ECR-CALC-0409.calcSubjectReopenNoOwner";

    /// <summary>Ключ: проєкт-власник місяця поза вікном.</summary>
    public const string OwnerOutsideWindowKey = "err.ECR-CALC-0409.calcSubjectReopenOutsideWindow";

    /// <summary>Ключ: проєкт-власник місяця архівний або архівується.</summary>
    public const string OwnerArchivedKey = "err.ECR-CALC-0409.calcSubjectReopenOwnerArchived";

    /// <summary>Повертає погоджений період у роботу.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="reason">Причина.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    /// <exception cref="BusinessRuleException">Причини немає чи вона задовга (422); період не погоджено, власника немає, власник поза вікном або архівний (409).</exception>
    public async Task<CalcSubjectPeriodDto> HandleAsync(int subjectId, int periodKey, string? reason, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        _ = RunCalcSubjectHandler.Bounds(periodKey);

        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > CalcSubjectPeriod.MaxReopenReasonLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина повернення місяця в роботу обов'язкова, до {CalcSubjectPeriod.MaxReopenReasonLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ReasonRequiredKey,
                    ["max"] = CalcSubjectPeriod.MaxReopenReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        var subject = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var now = clock.UtcNow;
            var owner = await RequireOwnerInWindowAsync(subject, periodKey, now, innerCt).ConfigureAwait(false);

            var before = await store.ReopenPeriodAsync(subjectId, periodKey, profile.UserId, trimmed, now, innerCt).ConfigureAwait(false)
                         ?? throw Refuse(NotApprovedKey, $"Period {periodKey} of calculation {subject.Code} is not approved: nothing to return.", subject, periodKey);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    now,
                    // ⚠ Нуль, як у діях над вікном проєкту: місяць потоку версії шаблону не належить.
                    TemplateVersionId: 0,
                    EntityType: AuditEntityType,
                    EntityId: subjectId,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: AuditOperation,
                    OldJson: JsonSerializer.Serialize(new
                    {
                        calcSubjectCode = subject.Code,
                        periodKey,
                        status = nameof(CalcSubjectPeriodStatus.Approved),
                        approvedAt = before.ApprovedAt,
                        approvedByUserId = before.ApprovedByUserId,
                    }),
                    NewJson: JsonSerializer.Serialize(new
                    {
                        calcSubjectCode = subject.Code,
                        periodKey,
                        status = nameof(CalcSubjectPeriodStatus.Open),
                        ownerProjectId = owner.ProjectId,
                        ownerProjectCode = owner.ProjectCode,
                    }),
                    ChangeReason: trimmed,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var period = await store.FindPeriodAsync(subjectId, periodKey, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Period {periodKey} of subject {subjectId} vanished after being returned to work.");
        var stamp = (await store.CompositionStampsAsync(subjectId, [periodKey], ct).ConfigureAwait(false)).GetValueOrDefault(periodKey);
        return CalcSubjectService.Dto(period, stamp);
    }

    /// <summary>Проєкт-власник місяця: єдиний, не архівний і в своєму вікні — інакше відмова.</summary>
    private async Task<CalcSubjectOwnerProject> RequireOwnerInWindowAsync(
        CalcSubjectInfo subject, int periodKey, DateTime now, CancellationToken ct)
    {
        var projects = await store.OwnerProjectsAsync(subject.Id, ct).ConfigureAwait(false);

        // Власник — тим самим правилом, що й усюди (StreamOwner): для нього важать лише дати проєкту прив'язки.
        var ownerId = StreamOwner.OwnerOf(
            periodKey,
            [.. projects.Select(p => new CalcSubjectProjectLink(p.ProjectId, p.ProjectCode, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, 0, 0, 0, []))]);
        var owner = ownerId is { } id ? projects.First(p => p.ProjectId == id) : null;
        if (owner is null)
        {
            throw Refuse(
                NoOwnerKey,
                $"Місяць {periodKey} розрахунку {subject.Code} не має єдиного проєкту-власника: повернути в роботу не можна.",
                subject,
                periodKey);
        }

        if (owner.Status == ProjectStatus.Archived || owner.IsArchiving)
        {
            throw Refuse(
                OwnerArchivedKey,
                $"Проєкт {owner.ProjectCode} — власник місяця {periodKey} розрахунку {subject.Code} — в архіві: повернути в роботу не можна.",
                subject,
                periodKey,
                owner);
        }

        var window = await windowResolver
            .ResolveAsync(
                windowDefaults,
                new ProjectWindowFacts(owner.PeriodStart, owner.PeriodEnd, owner.WindowOffsetDays, owner.TimeZoneId),
                ct)
            .ConfigureAwait(false);
        if (now < window.StartsAtUtc || now >= window.EndsAtUtc)
        {
            throw Refuse(
                OwnerOutsideWindowKey,
                $"Вікно проєкту {owner.ProjectCode} — власника місяця {periodKey} розрахунку {subject.Code} — закрите: повернути в роботу не можна.",
                subject,
                periodKey,
                owner);
        }

        return owner;
    }

    private static BusinessRuleException Refuse(
        string messageKey, string message, CalcSubjectInfo subject, int periodKey, CalcSubjectOwnerProject? owner = null)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = messageKey,
            ["code"] = subject.Code,
            ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
        };
        if (owner is not null)
        {
            details["projectCode"] = owner.ProjectCode;
        }

        return new BusinessRuleException(ErrorCodes.MethodologyConflict, message, details);
    }
}
