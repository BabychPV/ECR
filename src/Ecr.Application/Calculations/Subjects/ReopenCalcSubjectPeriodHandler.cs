// src/Ecr.Application/Calculations/Subjects/ReopenCalcSubjectPeriodHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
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
/// ⛔ Refused when a project that reads the month (its dates hold the first day of the month) is outside its window
/// (<see cref="IProjectWindowResolver"/>), archived or being archived. fx-stream-clone-viewcolumns-422 (AC-2): the rule holds
/// for any number of readers — a month read by none is returned (no window to protect), with two or more each is checked.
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
    /// <exception cref="BusinessRuleException">Причини немає чи вона задовга (422); період не погоджено, проєкт, що читає місяць, поза вікном або архівний (409).</exception>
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
            var owner = await RequireReadersInWindowAsync(subject, periodKey, now, innerCt).ConfigureAwait(false);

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
                        ownerProjectId = owner?.ProjectId,
                        ownerProjectCode = owner?.ProjectCode,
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

    /// <summary>
    /// fx-stream-clone-viewcolumns-422 (AC-2): every project that reads the month (its dates hold the first day of the month,
    /// the same test as <see cref="StreamOwner.OwnerOf"/>) must be active and inside its window. A month read by no project has
    /// no window to protect and is returned; the single reader is the owner written to the audit.
    /// </summary>
    private async Task<CalcSubjectOwnerProject?> RequireReadersInWindowAsync(
        CalcSubjectInfo subject, int periodKey, DateTime now, CancellationToken ct)
    {
        var first = new DateOnly(periodKey / 100, periodKey % 100, 1);
        var readers = (await store.OwnerProjectsAsync(subject.Id, ct).ConfigureAwait(false))
            .Where(p => p.PeriodStart <= first && first <= p.PeriodEnd)
            .ToList();
        foreach (var reader in readers)
        {
            await RequireOwnerInWindowAsync(subject, periodKey, reader, now, ct).ConfigureAwait(false);
        }

        return readers.Count == 1 ? readers[0] : null;
    }

    /// <summary>A project reading the month: not archived and inside its window, otherwise a refusal that names it.</summary>
    private async Task RequireOwnerInWindowAsync(
        CalcSubjectInfo subject, int periodKey, CalcSubjectOwnerProject owner, DateTime now, CancellationToken ct)
    {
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
    }

    private static BusinessRuleException Refuse(
        string messageKey, string message, CalcSubjectInfo subject, int periodKey, CalcSubjectOwnerProject? owner = null)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = messageKey,
            ["code"] = subject.Code,
            ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
            [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
        };
        if (owner is not null)
        {
            details["projectCode"] = owner.ProjectCode;
        }

        return new BusinessRuleException(ErrorCodes.MethodologyConflict, message, details);
    }
}
