// src/Ecr.Application/Projects/ProjectStreamEnforcementHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects;

/// <summary>Порушення «один потік — один об'єкт», яке зачіпає проєкт.</summary>
/// <param name="CalcSubjectId">Потік.</param>
/// <param name="StreamCode">Код потоку.</param>
/// <param name="Kind">Вид: перетин дат або різні пояси.</param>
/// <param name="OtherProjectId">Інший проєкт потоку; <c>null</c> — викликач його не бачить.</param>
/// <param name="OtherProjectCode">Код іншого проєкту; <c>null</c> — викликач його не бачить.</param>
/// <param name="OtherPeriodStart">Перший день іншого проєкту.</param>
/// <param name="OtherPeriodEnd">Останній день іншого проєкту.</param>
/// <param name="OtherTimeZoneId">Пояс іншого проєкту.</param>
public sealed record ProjectStreamEnforcementViolation(
    int CalcSubjectId,
    string StreamCode,
    StreamBindingViolationKind Kind,
    int? OtherProjectId,
    string? OtherProjectCode,
    DateOnly? OtherPeriodStart,
    DateOnly? OtherPeriodEnd,
    string? OtherTimeZoneId);

/// <summary>Перегляд перед перемиканням правил потоків на проєкті.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Level">Чинний рівень.</param>
/// <param name="Violations">Порушення (до <see cref="ProjectStreamEnforcementPlan.MaxViolations"/>).</param>
/// <param name="TotalViolations">Скільки порушень усього.</param>
/// <param name="CanEnable">Суворі правила можна ввімкнути: порушень немає.</param>
/// <param name="MonthsWithoutOwner">
/// ДОВІДКА (не блокує): скільки місяців потоків проєкту зі збереженими рядками не мають єдиного проєкту-власника
/// (набір 4 звіту перед-перевірки).
/// </param>
/// <param name="RowsWithoutOwner">ДОВІДКА (не блокує): скільки збережених рядків у цих місяцях.</param>
public sealed record ProjectStreamEnforcementPreview(
    int ProjectId,
    StreamEnforcement Level,
    IReadOnlyList<ProjectStreamEnforcementViolation> Violations,
    int TotalViolations,
    bool CanEnable,
    int MonthsWithoutOwner,
    int RowsWithoutOwner);

/// <summary>Правила потоків на проєкті після зміни.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Level">Рівень.</param>
public sealed record ProjectStreamEnforcementView(int ProjectId, StreamEnforcement Level);

/// <summary>Запит зміни правил потоків на проєкті.</summary>
/// <param name="Level">Новий рівень.</param>
/// <param name="Reason">Причина; обов'язкова.</param>
public sealed record ChangeStreamEnforcementRequest(StreamEnforcement? Level, string? Reason);

/// <summary>
/// ✎ project-window (етап 4, рішення людини 13.12): спільний розрахунок порушень — і для перегляду, і для ввімкнення
/// (увімкнення відмовляє рівно на тому, що показав перегляд).
/// </summary>
internal static class ProjectStreamEnforcementPlan
{
    /// <summary>Скільки порушень найбільше називає відповідь (кількість — повна).</summary>
    public const int MaxViolations = 200;

    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "ChangeStreamEnforcement";

    /// <summary>
    /// Порушення проєкту: кожен недовідковий потік проєкту × кожен ІНШИЙ проєкт цього потоку, з яким перетинаються дати
    /// або різниться пояс. Та сама логіка, що в <c>tools/calc-streams/precheck-stream-enforcement.sql</c> (набори 1–2):
    /// порівнюються лише дати проєктів, рівень правил іншого проєкту не важить.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="bindings">Прив'язки потоків проєкту з усіма проєктами тих потоків.</param>
    /// <param name="visible">Чи бачить викликач інший проєкт (невидимий лишається без коду й дат).</param>
    public static IReadOnlyList<ProjectStreamEnforcementViolation> Violations(
        int projectId, IReadOnlyList<StreamEnforcementBinding> bindings, Func<int, bool> visible)
    {
        var result = new List<ProjectStreamEnforcementViolation>();
        foreach (var stream in bindings.GroupBy(b => (b.CalcSubjectId, b.StreamCode)).OrderBy(g => g.Key.StreamCode, StringComparer.Ordinal))
        {
            if (stream.FirstOrDefault(b => b.Project.ProjectId == projectId)?.Project is not { } mine)
            {
                continue;
            }

            foreach (var other in stream.Select(b => b.Project).Where(p => p.ProjectId != projectId).OrderBy(p => p.ProjectId))
            {
                if (StreamBindingRule.Between(mine, other) is not { } kind)
                {
                    continue;
                }

                result.Add(visible(other.ProjectId)
                    ? new ProjectStreamEnforcementViolation(
                        stream.Key.CalcSubjectId, stream.Key.StreamCode, kind, other.ProjectId, other.ProjectCode,
                        other.PeriodStart, other.PeriodEnd, other.TimeZoneId)
                    : new ProjectStreamEnforcementViolation(
                        stream.Key.CalcSubjectId, stream.Key.StreamCode, kind, null, null, null, null, null));
            }
        }

        return result;
    }
}

/// <summary>
/// ✎ project-window (етап 4, рішення людини 13.12): перегляд перед перемиканням правил потоків на проєкті
/// (<c>POST …/stream-enforcement/preview</c>) — чинний рівень і порушення «один потік — один об'єкт». Нічого не змінює.
/// Право <c>Project.Manage</c> у проєкті й грант <c>Manage</c>.
/// </summary>
public sealed class PreviewStreamEnforcementHandler(
    ICalcSubjectStreamAdminStore streams,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Перегляд.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectStreamEnforcementPreview> HandleAsync(int projectId, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        var found = await streams.BindingProjectsAsync([projectId], ct).ConfigureAwait(false);
        var project = found.Count > 0 ? found[0] : throw ProjectVisibility.NotFound(projectId);

        var bindings = await streams.EnforcementBindingsAsync(projectId, ct).ConfigureAwait(false);
        var violations = ProjectStreamEnforcementPlan.Violations(projectId, bindings, id => ProjectVisibility.IsVisible(profile, id));

        // Довідка, не умова: місяці без власника увімкнення не блокують (рішення координатора 13.12).
        var ownerless = await streams.OwnerlessMonthsAsync(projectId, ct).ConfigureAwait(false);
        return new ProjectStreamEnforcementPreview(
            projectId,
            project.Enforced ? StreamEnforcement.Enforced : StreamEnforcement.Legacy,
            [.. violations.Take(ProjectStreamEnforcementPlan.MaxViolations)],
            violations.Count,
            violations.Count == 0,
            ownerless.Months,
            ownerless.Rows);
    }
}

/// <summary>
/// ✎ project-window (етап 4, рішення людини 13.12): перемикання правил потоків PI на проєкті
/// (<c>PUT …/stream-enforcement</c>) з обов'язковою причиною. Право <c>Project.Manage</c> у проєкті й грант <c>Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Увімкнення суворих правил ВІДМОВЛЯЄ <c>409 streamEnforcementViolations</c>, поки є порушення (ті самі, що показує
/// перегляд); перевірка — у транзакції, під блоком рядка проєкту. Вимкнення порушень не перевіряє — це шлях відкату.
/// Архівований проєкт — відмова в обидва боки (як у дій над вікном). Той самий рівень — без змін і без запису в журнал.
/// Журнал — <c>aud.StructureChange</c> (<c>Project</c> / <c>ChangeStreamEnforcement</c>) з причиною.
/// </remarks>
public sealed class ChangeStreamEnforcementHandler(
    IDocumentAccessModeStore projects,
    ICalcSubjectStreamAdminStore streams,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Ключ: причина обов'язкова.</summary>
    public const string ReasonRequiredKey = "err.ECR-REQ-0422.streamEnforcementReasonRequired";

    /// <summary>Ключ: невідомий рівень.</summary>
    public const string LevelInvalidKey = "err.ECR-REQ-0422.streamEnforcementLevelInvalid";

    /// <summary>Ключ: є порушення — суворі правила не вмикаються.</summary>
    public const string ViolationsKey = "err.ECR-PRD-0409.streamEnforcementViolations";

    /// <summary>Ключ: проєкт архівований.</summary>
    public const string ArchivedKey = "err.ECR-PRD-0409.projectArchivedStreamEnforcement";

    /// <summary>Змінює рівень правил потоків.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="level">Новий рівень.</param>
    /// <param name="reason">Причина.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права чи гранта.</exception>
    /// <exception cref="NotFoundException">Проєкту немає.</exception>
    /// <exception cref="BusinessRuleException">Причини немає чи рівень невідомий (422).</exception>
    /// <exception cref="ConcurrencyConflictException">Є порушення або проєкт архівований (409).</exception>
    public async Task<ProjectStreamEnforcementView> HandleAsync(
        int projectId, StreamEnforcement? level, string? reason, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        // ⛔ Число поза переліком JSON пропускає: невідомий рівень — 422, а не «якось збережеться».
        if (level is not { } target || !Enum.IsDefined(target))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Рівень правил потоків — Legacy або Enforced.",
                new Dictionary<string, object?> { ["messageKey"] = LevelInvalidKey });
        }

        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > ProjectWindowChange.MaxReasonLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина зміни правил потоків обов'язкова, до {ProjectWindowChange.MaxReasonLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ReasonRequiredKey,
                    ["max"] = ProjectWindowChange.MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var project = await projects.FindForUpdateAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);

            if (project.Status == ProjectStatus.Archived || project.IsArchiving)
            {
                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Проєкт {project.Code} архівований: правила потоків не змінюються.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = ArchivedKey,
                        ["projectCode"] = project.Code,
                    });
            }

            var before = project.StreamEnforcement;
            if (before == target)
            {
                return;
            }

            if (target == StreamEnforcement.Enforced)
            {
                var bindings = await streams.EnforcementBindingsAsync(projectId, innerCt).ConfigureAwait(false);
                var violations = ProjectStreamEnforcementPlan
                    .Violations(projectId, bindings, id => ProjectVisibility.IsVisible(profile, id));
                if (violations.Count > 0)
                {
                    throw new ConcurrencyConflictException(
                        "ECR-PRD-0409",
                        $"Проєкт {project.Code}: суворі правила потоків не вмикаються — є порушення ({violations.Count}).",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = ViolationsKey,
                            ["projectCode"] = project.Code,
                            ["count"] = violations.Count.ToString(CultureInfo.InvariantCulture),
                            ["streams"] = string.Join(", ", violations.Select(v => v.StreamCode).Distinct(StringComparer.Ordinal).Take(20)),
                            ["violations"] = violations.Take(ProjectStreamEnforcementPlan.MaxViolations).ToList(),
                        });
                }
            }

            project.ChangeStreamEnforcement(target);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    // ⚠ Нуль, як у зміні вікна: налаштування проєкту, не версії шаблону.
                    TemplateVersionId: 0,
                    EntityType: "Project",
                    EntityId: project.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: ProjectStreamEnforcementPlan.AuditOperation,
                    OldJson: JsonSerializer.Serialize(new { streamEnforcement = before.ToString() }),
                    NewJson: JsonSerializer.Serialize(new { streamEnforcement = target.ToString() }),
                    ChangeReason: trimmed,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return new ProjectStreamEnforcementView(projectId, target);
    }
}
