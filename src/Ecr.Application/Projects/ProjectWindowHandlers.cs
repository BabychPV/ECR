// src/Ecr.Application/Projects/ProjectWindowHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;

namespace Ecr.Application.Projects;

/// <summary>Вікно проєкту для показу: власне зміщення, джерело, чинне число й кінець вікна.</summary>
/// <param name="WindowOffsetDays">Власне зміщення; <c>null</c> — «як у системі».</param>
/// <param name="WindowOffsetSource">Звідки чинне число.</param>
/// <param name="EffectiveWindowOffsetDays">Чинне зміщення, днів.</param>
/// <param name="WindowEndsAtUtc">Кінець вікна (виключно), UTC.</param>
/// <param name="WindowLastDay">Останній день вікна включно (дата майданчика).</param>
public sealed record ProjectWindowView(
    int? WindowOffsetDays,
    ProjectWindowSource WindowOffsetSource,
    int EffectiveWindowOffsetDays,
    DateTime WindowEndsAtUtc,
    DateOnly WindowLastDay)
{
    /// <summary>З розв'язаного вікна.</summary>
    /// <param name="window">Вікно.</param>
    /// <param name="own">Власне зміщення проєкту.</param>
    public static ProjectWindowView Of(ProjectWindow window, int? own)
        => new(own, window.Source, window.OffsetDays, window.EndsAtUtc, window.Grace.LastDay);
}

/// <summary>Зміна стану періоду проєкту, яку дасть (чи дала) дія.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Before">Стан до.</param>
/// <param name="After">Стан після.</param>
public sealed record ProjectWindowPeriodChange(int PeriodKey, PeriodState Before, PeriodState After);

/// <summary>Шаблон із власним правилом, вікно якого зсунеться.</summary>
/// <param name="ProjectTemplateId">Рядок шаблону в проєкті.</param>
/// <param name="TemplateId">Шаблон.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="RuleKind">Вид правила.</param>
/// <param name="EndsAtBeforeUtc">Кінець вікна шаблону до.</param>
/// <param name="EndsAtAfterUtc">Кінець вікна шаблону після.</param>
/// <param name="YearStateBefore">Стан річних даних сьогодні до (для «усе вікно»); <c>null</c> — не застосовне.</param>
/// <param name="YearStateAfter">Стан річних даних сьогодні після.</param>
public sealed record ProjectWindowTemplateChange(
    int ProjectTemplateId,
    int TemplateId,
    string TemplateCode,
    ProjectTemplateRuleKind RuleKind,
    DateTime EndsAtBeforeUtc,
    DateTime EndsAtAfterUtc,
    PeriodState? YearStateBefore,
    PeriodState? YearStateAfter);

/// <summary>Шаблон, власне вікно якого стало б ширшим за проєкт, — дія відмовляє.</summary>
/// <param name="ProjectTemplateId">Рядок шаблону в проєкті.</param>
/// <param name="TemplateId">Шаблон.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="WindowOffsetDays">Власне зміщення шаблону.</param>
public sealed record ProjectWindowTemplateConflict(int ProjectTemplateId, int TemplateId, string TemplateCode, int WindowOffsetDays);

/// <summary>Попередній перегляд зміни вікна проєкту.</summary>
/// <param name="Current">Вікно зараз.</param>
/// <param name="Proposed">Вікно після зміни.</param>
/// <param name="Periods">Періоди, стан яких зміниться сьогодні (рівно те, що зробить збереження).</param>
/// <param name="Templates">Шаблони з власним правилом, вікно яких зсунеться.</param>
/// <param name="WiderTemplates">Шаблони, ширші за нове вікно, — збереження відмовить, доки їх не звужено.</param>
public sealed record ProjectWindowPreview(
    ProjectWindowView Current,
    ProjectWindowView Proposed,
    IReadOnlyList<ProjectWindowPeriodChange> Periods,
    IReadOnlyList<ProjectWindowTemplateChange> Templates,
    IReadOnlyList<ProjectWindowTemplateConflict> WiderTemplates);

/// <summary>Результат зміни вікна проєкту.</summary>
/// <param name="Window">Нове вікно.</param>
/// <param name="Periods">Періоди, стан яких змінено наздоганянням.</param>
public sealed record ProjectWindowChangeResult(ProjectWindowView Window, IReadOnlyList<ProjectWindowPeriodChange> Periods);

/// <summary>Запит попереднього перегляду зміни вікна.</summary>
/// <param name="OffsetDays">Нове власне зміщення; <c>null</c> — «як у системі».</param>
public sealed record ProjectWindowPreviewRequest(int? OffsetDays);

/// <summary>Запит зміни вікна.</summary>
/// <param name="OffsetDays">Нове власне зміщення; <c>null</c> — «як у системі».</param>
/// <param name="Reason">Причина; обов'язкова.</param>
public sealed record ChangeProjectWindowRequest(int? OffsetDays, string Reason);

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 4, рішення 4-A): спільний розрахунок наслідків зміни вікна — і для перегляду, і для
/// збереження (перегляд = те, що потім зробить збереження).
/// </summary>
internal static class ProjectWindowPlan
{
    /// <summary>Тип сутності в журналі структурних змін.</summary>
    public const string AuditEntityType = "Project";

    /// <summary>Операція в журналі.</summary>
    public const string AuditOperation = "ChangeWindow";

    /// <summary>Причина переходів стану в журналі наздоганяння.</summary>
    public const string StateCatchUpReason = "Project window changed";

    public static void EnsureOffset(int? offsetDays)
    {
        if (offsetDays is { } days && (days < ProjectWindowSettings.MinOffsetDays || days > ProjectWindowSettings.MaxOffsetDays))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Зміщення вікна проєкту — від {ProjectWindowSettings.MinOffsetDays} до {ProjectWindowSettings.MaxOffsetDays} днів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.windowOffsetOutOfRange",
                    ["min"] = ProjectWindowSettings.MinOffsetDays.ToString(CultureInfo.InvariantCulture),
                    ["max"] = ProjectWindowSettings.MaxOffsetDays.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    public static void EnsureNotArchived(Project project)
    {
        if (project.Status == ProjectStatus.Archived)
        {
            throw Archived(project);
        }
    }

    /// <summary>
    /// F328: the same refusal under the locks of the archiving, in its order (the periods by number, then the project), so a window can't
    /// open periods of a year archived meanwhile.
    /// </summary>
    public static async Task LockNotArchivedAsync(IPeriodStore periods, Project project, CancellationToken ct)
    {
        foreach (var period in project.Periods.OrderBy(p => p.Id).ToList())
        {
            _ = await periods.LockAsync(period.Id, ct).ConfigureAwait(false);
        }

        await periods.LockProjectCalendarAsync(project.Id, ct).ConfigureAwait(false);

        // The tracked project keeps what was read before the locks, so the database is asked.
        if (project.Status == ProjectStatus.Archived
            || await periods.IsProjectArchivedOrArchivingAsync(project.Id, ct).ConfigureAwait(false))
        {
            throw Archived(project);
        }
    }

    private static ConcurrencyConflictException Archived(Project project)
        => new(
            "ECR-PRD-0409",
            $"Проєкт {project.Code} архівований: вікно не змінюється.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0409.projectArchivedWindow",
                ["projectCode"] = project.Code,
            });

    public static async Task<ProjectWindowPreview> PreviewAsync(
        Project project,
        int? offsetDays,
        IReadOnlyDictionary<int, string> templateCodes,
        DateTime now,
        IProjectWindowDefaults? defaults,
        IProjectWindowResolver? resolver,
        CancellationToken ct)
    {
        var systemDefault = await ProjectWindowResolution.SystemOffsetDaysAsync(defaults, ct).ConfigureAwait(false);
        var autoReopen = await ProjectWindowResolution.YearEndAutoReopenAsync(defaults, ct).ConfigureAwait(false);
        var resolve = resolver.OrDefault();

        var before = ProjectWindowFacts.Of(project);
        var after = before with { WindowOffsetDays = offsetDays };
        var current = resolve.Resolve(before, systemDefault) with { YearEndAutoReopen = autoReopen };
        var proposed = resolve.Resolve(after, systemDefault) with { YearEndAutoReopen = autoReopen };

        // Наздоганяння діє лише в активному проєкті (PeriodStateCatchUp) — і перегляд тоді порожній.
        var periods = project.Status != ProjectStatus.Active
            ? []
            : project.Periods
                .OrderBy(p => p.PeriodKeyValue)
                .Select(p => new ProjectWindowPeriodChange(
                    p.PeriodKeyValue, p.State, PeriodStateCatchUp.TargetState(p, now, proposed.PeriodGrace)))
                .Where(c => c.Before != c.After)
                .ToList();

        var templates = new List<ProjectWindowTemplateChange>();
        var wider = new List<ProjectWindowTemplateConflict>();
        foreach (var pt in project.Templates.OrderBy(t => t.Id))
        {
            var code = templateCodes.GetValueOrDefault(pt.Id) ?? pt.TemplateId.ToString(CultureInfo.InvariantCulture);
            if (pt.WindowOffsetDays is { } own && own > proposed.OffsetDays)
            {
                wider.Add(new ProjectWindowTemplateConflict(pt.Id, pt.TemplateId, code, own));
            }

            if (pt.RuleKind == ProjectTemplateRuleKind.Inherit)
            {
                continue;
            }

            var oldWindow = resolve.ResolveTemplate(before, systemDefault, pt.WindowOffsetDays);
            var newWindow = resolve.ResolveTemplate(after, systemDefault, pt.WindowOffsetDays);
            if (oldWindow.EndsAtUtc == newWindow.EndsAtUtc)
            {
                continue;
            }

            templates.Add(new ProjectWindowTemplateChange(
                pt.Id, pt.TemplateId, code, pt.RuleKind, oldWindow.EndsAtUtc, newWindow.EndsAtUtc,
                TemplatePeriodRule.YearLevelData(pt.RuleKind, oldWindow.Grace, now),
                TemplatePeriodRule.YearLevelData(pt.RuleKind, newWindow.Grace, now)));
        }

        return new ProjectWindowPreview(
            ProjectWindowView.Of(current, before.WindowOffsetDays),
            ProjectWindowView.Of(proposed, offsetDays),
            periods,
            templates,
            wider);
    }

    public static ConcurrencyConflictException Wider(IReadOnlyList<ProjectWindowTemplateConflict> wider)
        => new(
            "ECR-PRD-0409",
            "Вікно шаблонів ширше за нове вікно проєкту: спершу звузьте їх.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0409.templateWindowWider",
                ["templates"] = string.Join(", ", wider.Select(w => w.TemplateCode)),
                ["widerTemplates"] = wider,
            });
}

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 4): попередній перегляд зміни вікна проєкту (<c>POST …/window/preview</c>). Право
/// <c>Project.Manage</c> у проєкті й грант <c>Manage</c>.
/// </summary>
public sealed class PreviewProjectWindowHandler(
    IPeriodStore periods,
    IProjectTemplateStore projectTemplates,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Перегляд.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="offsetDays">Нове власне зміщення; <c>null</c> — «як у системі».</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectWindowPreview> HandleAsync(int projectId, int? offsetDays, CancellationToken ct)
    {
        await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        ProjectWindowPlan.EnsureOffset(offsetDays);

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);
        ProjectWindowPlan.EnsureNotArchived(project);

        var codes = (await projectTemplates.ListAsync(projectId, ct).ConfigureAwait(false))
            .ToDictionary(r => r.ProjectTemplateId, r => r.TemplateCode);

        return await ProjectWindowPlan
            .PreviewAsync(project, offsetDays, codes, clock.UtcNow, windowDefaults, windowResolver, ct)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 4, рішення 4-A): зміна вікна проєкту з причиною (<c>PUT …/window</c>). Право
/// <c>Project.Manage</c> у проєкті й грант <c>Manage</c>; архівований проєкт — відмова; шаблон із власним зміщенням, ширшим
/// за нове вікно, — відмова з переліком. Журнал <c>doc.ProjectWindowChange</c> і <c>aud.StructureChange</c>, далі —
/// наздоганяння станів періодів (<see cref="PeriodStateCatchUp"/>) тією самою транзакцією.
/// </summary>
public sealed class ChangeProjectWindowHandler(
    IPeriodStore periods,
    IProjectTemplateStore projectTemplates,
    IProjectWindowStore windows,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IMaterializationScheduler? materialization = null,
    IOpenedPeriodRecalculation? openedRecalculation = null,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // fx-reopen-after-version-migration: closed months a longer window makes recalculable again.
    IUnlockedMonthRecalculation? unlocked = null,

    // integ-recalc-self-heal (A2): the opened-period recalculation as an intent in the change's transaction.
    IRecalcOutbox? recalcOutbox = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Змінює вікно.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="offsetDays">Нове власне зміщення; <c>null</c> — «як у системі».</param>
    /// <param name="reason">Причина.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectWindowChangeResult> HandleAsync(int projectId, int? offsetDays, string reason, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        ProjectWindowPlan.EnsureOffset(offsetDays);
        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > ProjectWindowChange.MaxReasonLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина зміни вікна обов'язкова, до {ProjectWindowChange.MaxReasonLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.windowReasonRequired",
                    ["max"] = ProjectWindowChange.MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        var codes = (await projectTemplates.ListAsync(projectId, ct).ConfigureAwait(false))
            .ToDictionary(r => r.ProjectTemplateId, r => r.TemplateCode);

        ProjectWindowChangeResult? result = null;
        IReadOnlyList<int> toMaterialize = [];
        IReadOnlyList<int> toRecalculate = [];
        RecalcIntentRef? migrated = null;
        RecalcIntentRef? openedIntent = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var now = clock.UtcNow;
            var project = await periods.FindProjectAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);
            await ProjectWindowPlan.LockNotArchivedAsync(periods, project, innerCt).ConfigureAwait(false);

            var plan = await ProjectWindowPlan
                .PreviewAsync(project, offsetDays, codes, now, windowDefaults, windowResolver, innerCt)
                .ConfigureAwait(false);
            if (plan.WiderTemplates.Count > 0)
            {
                throw ProjectWindowPlan.Wider(plan.WiderTemplates);
            }

            // Months only an open window makes recalculable: closed (also when the state job is late) while the window is over.
            var (before, window) = await RecalculationWritePolicy
                .WindowOfAsync(project, windowResolver, windowDefaults, now, innerCt).ConfigureAwait(false);
            List<int> locked = before == RecalculationWindowState.Open
                ? []
                : [.. project.Periods
                    .Where(p => p.State == PeriodState.Closed
                                || PeriodStateCatchUp.TargetState(p, now, window.PeriodGrace) == PeriodState.Closed)
                    .Select(p => p.PeriodKeyValue)];

            var old = project.WindowOffsetDays;
            project.ChangeWindowOffset(offsetDays);
            windows.AddChange(new ProjectWindowChange(project.Id, old, offsetDays, trimmed, profile.UserId, now));

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    now,
                    // ⚠ Нуль, як у зміні політики: вікно — налаштування проєкту, не версії шаблону (B74: версії проєкту не читаємо).
                    TemplateVersionId: 0,
                    EntityType: ProjectWindowPlan.AuditEntityType,
                    EntityId: project.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: ProjectWindowPlan.AuditOperation,
                    OldJson: JsonSerializer.Serialize(new
                    {
                        windowOffsetDays = old,
                        effectiveWindowOffsetDays = plan.Current.EffectiveWindowOffsetDays,
                        windowEndsAtUtc = plan.Current.WindowEndsAtUtc,
                    }),
                    NewJson: JsonSerializer.Serialize(new
                    {
                        windowOffsetDays = offsetDays,
                        effectiveWindowOffsetDays = plan.Proposed.EffectiveWindowOffsetDays,
                        windowEndsAtUtc = plan.Proposed.WindowEndsAtUtc,
                    }),
                    ChangeReason: trimmed,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            var advanced = await PeriodStateCatchUp
                .ApplyAsync(
                    project, now, audit, profile.UserId, ProjectWindowPlan.StateCatchUpReason, currentUser.CorrelationId,
                    innerCt, windowDefaults, windowResolver)
                .ConfigureAwait(false);
            toMaterialize = PeriodStateCatchUp.ToMaterialize(advanced);
            toRecalculate = PeriodStateCatchUp.ToRecalculate(advanced);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            var (after, _) = await RecalculationWritePolicy
                .WindowOfAsync(project, windowResolver, windowDefaults, now, innerCt).ConfigureAwait(false);
            migrated = unlocked is null || locked.Count == 0 || after != RecalculationWindowState.Open
                ? null
                : await unlocked.MarkAsync(new UnlockedMonths(projectId, PeriodKeys: locked), innerCt).ConfigureAwait(false);

            // After the jobs of the opened months: every change takes the locks of the job queue first and those of the outbox last.
            openedIntent = await recalcOutbox
                .TryAddAsync(
                    openedRecalculation is null || toRecalculate.Count == 0
                        ? null
                        : Calculations.RecalcIntents.ForOpenedPeriods(projectId, toRecalculate),
                    innerCt)
                .ConfigureAwait(false);

            result = new ProjectWindowChangeResult(
                plan.Proposed,
                [.. advanced.Select(a => new ProjectWindowPeriodChange(a.Period.PeriodKeyValue, a.Before, a.After))]);
        }, ct).ConfigureAwait(false);

        // First after the commit: a failure of a later step must not lose the recalculation.
        if (unlocked is not null)
        {
            await unlocked.EnqueueAsync(migrated, CancellationToken.None).ConfigureAwait(false);
        }

        // ⚠ Після коміту, як у зміні політики: відкритий наздоганянням період — матеріалізація й перерахунок.
        if (materialization is not null && toMaterialize.Count > 0)
        {
            await materialization.EnqueueAfterTransitionAsync(projectId, toMaterialize, ct).ConfigureAwait(false);
        }

        if (openedRecalculation is not null && toRecalculate.Count > 0)
        {
            await recalcOutbox
                .AfterCommitAsync(openedIntent, () => openedRecalculation.RequestAsync(projectId, toRecalculate, ct), ct)
                .ConfigureAwait(false);
        }

        return result!;
    }
}

/// <summary>Запит зміни власника проєкту.</summary>
/// <param name="UserId">Новий власник; <c>null</c> — зняти.</param>
public sealed record SetProjectOwnerRequest(int? UserId);

/// <summary>Власник проєкту.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="OwnerUserId">Власник; <c>null</c> — не призначено.</param>
/// <param name="OwnerDisplayName">Ім'я власника.</param>
public sealed record ProjectOwnerView(int ProjectId, int? OwnerUserId, string? OwnerDisplayName);

/// <summary>
/// ✎ project-window (етап 2, рішення 24-A): власник проєкту (<c>PUT …/owner</c>). Право <c>Project.Manage</c> у проєкті й
/// грант <c>Manage</c>; архівований проєкт — відмова; невідомий користувач — 422.
/// </summary>
public sealed class SetProjectOwnerHandler(
    IPeriodStore periods,
    IProjectWindowStore windows,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Операція в журналі.</summary>
    public const string AuditOperation = "ChangeOwner";

    /// <summary>Змінює власника.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="userId">Новий власник; <c>null</c> — зняти.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectOwnerView> HandleAsync(int projectId, int? userId, CancellationToken ct)
    {
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        string? name = null;
        if (userId is { } id)
        {
            name = id > 0 ? await windows.FindUserDisplayNameAsync(id, ct).ConfigureAwait(false) : null;
            if (name is null)
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    $"Користувача {id} немає.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REQ-0422.projectOwnerUnknown",
                        ["userId"] = id.ToString(CultureInfo.InvariantCulture),
                    });
            }
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var project = await periods.FindProjectAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);
            await ProjectWindowPlan.LockNotArchivedAsync(periods, project, innerCt).ConfigureAwait(false);

            var old = project.OwnerUserId;
            project.AssignOwner(userId);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    // ⚠ Нуль, як у зміні політики: вікно — налаштування проєкту, не версії шаблону (B74: версії проєкту не читаємо).
                    TemplateVersionId: 0,
                    EntityType: ProjectWindowPlan.AuditEntityType,
                    EntityId: project.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: AuditOperation,
                    OldJson: JsonSerializer.Serialize(new { ownerUserId = old }),
                    NewJson: JsonSerializer.Serialize(new { ownerUserId = userId }),
                    ChangeReason: null,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return new ProjectOwnerView(projectId, userId, name);
    }
}

/// <summary>Запит правила шаблону в проєкті.</summary>
/// <param name="RuleKind">Вид правила.</param>
/// <param name="PeriodPolicyId">Набір зсувів — обов'язковий для помісячного правила, заборонений для решти.</param>
/// <param name="WindowOffsetDays">Власне зміщення вікна шаблону; <c>null</c> — «як у проєкті».</param>
/// <param name="YearEndAutoReopen">Перевизначення автоповернення; <c>null</c> — «як у системі».</param>
public sealed record SetProjectTemplateRuleRequest(
    ProjectTemplateRuleKind RuleKind, int? PeriodPolicyId, int? WindowOffsetDays, bool? YearEndAutoReopen);

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 6): правило шаблону в проєкті (<c>PUT …/templates/{projectTemplateId}/rule</c>). Право
/// <c>Project.Manage</c> у проєкті й грант <c>Manage</c>; архівований проєкт — відмова; вікно шаблону ширше за проєкт — 422.
/// </summary>
public sealed class SetProjectTemplateRuleHandler(
    IPeriodStore periods,
    IProjectTemplateStore projectTemplates,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Тип сутності в журналі.</summary>
    public const string RuleAuditEntityType = "ProjectTemplate";

    /// <summary>Операція в журналі.</summary>
    public const string RuleAuditOperation = "SetRule";

    /// <summary>Змінює правило.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="projectTemplateId">Рядок шаблону в проєкті.</param>
    /// <param name="request">Правило.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectTemplateDto> HandleAsync(
        int projectId, int projectTemplateId, SetProjectTemplateRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await Workflow.ApprovalRouteScopeAccess
            .RequireProjectManageAsync(access, currentUser, Permission, projectId, ct)
            .ConfigureAwait(false);

        if (!Enum.IsDefined(request.RuleKind)
            || (request.RuleKind == ProjectTemplateRuleKind.Monthly) != (request.PeriodPolicyId is not null))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Набір зсувів обов'язковий для помісячного правила і заборонений для решти.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.templateRulePolicy" });
        }

        if (request.PeriodPolicyId is { } policyId)
        {
            // Неіснуючий набір — 404 ECR-PRD-0404 (як у створенні проєкту).
            await periods.GetPolicyAsync(policyId, ct).ConfigureAwait(false);
        }

        int templateId = 0;
        ProjectWindowFacts? facts = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var project = await periods.FindProjectAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw ProjectVisibility.NotFound(projectId);
            await ProjectWindowPlan.LockNotArchivedAsync(periods, project, innerCt).ConfigureAwait(false);

            var pt = project.Templates.FirstOrDefault(t => t.Id == projectTemplateId)
                     ?? throw DetachProjectTemplateHandler.NotInProject(projectId, projectTemplateId);

            var window = await windowResolver
                .ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), innerCt)
                .ConfigureAwait(false);
            if (request.WindowOffsetDays is { } own && (own < 0 || own > window.OffsetDays))
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    $"Зміщення вікна шаблону — від 0 до чинного зміщення проєкту ({window.OffsetDays}).",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REQ-0422.templateWindowWider",
                        ["max"] = window.OffsetDays.ToString(CultureInfo.InvariantCulture),
                    });
            }

            var before = new { pt.RuleKind, pt.PeriodPolicyId, pt.WindowOffsetDays, pt.YearEndAutoReopen };
            pt.SetRule(
                request.RuleKind, request.PeriodPolicyId, request.WindowOffsetDays, request.YearEndAutoReopen,
                window.OffsetDays);
            templateId = pt.TemplateId;
            facts = ProjectWindowFacts.Of(project);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: RuleAuditEntityType,
                    EntityId: pt.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: RuleAuditOperation,
                    OldJson: JsonSerializer.Serialize(new
                    {
                        projectId,
                        ruleKind = before.RuleKind.ToString(),
                        periodPolicyId = before.PeriodPolicyId,
                        windowOffsetDays = before.WindowOffsetDays,
                        yearEndAutoReopen = before.YearEndAutoReopen,
                    }),
                    NewJson: JsonSerializer.Serialize(new
                    {
                        projectId,
                        ruleKind = request.RuleKind.ToString(),
                        periodPolicyId = request.PeriodPolicyId,
                        windowOffsetDays = request.WindowOffsetDays,
                        yearEndAutoReopen = request.YearEndAutoReopen,
                    }),
                    ChangeReason: null,
                    ChangedByUserId: profile.UserId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var row = await projectTemplates.FindAsync(projectId, templateId, ct).ConfigureAwait(false)
                  ?? throw ProjectVisibility.NotFound(projectId);
        var templateWindow = await windowResolver
            .ResolveTemplateAsync(windowDefaults, facts!, row.WindowOffsetDays, ct)
            .ConfigureAwait(false);
        return ProjectTemplateDto.From(row, templateWindow.EndsAtUtc);
    }
}
