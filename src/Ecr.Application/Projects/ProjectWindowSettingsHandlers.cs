// src/Ecr.Application/Projects/ProjectWindowSettingsHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects;

/// <summary>Системні налаштування вікна проєктів.</summary>
/// <param name="OffsetDays">Типове зміщення вікна, днів.</param>
/// <param name="YearEndAutoReopen">Автоматичне повторне відкриття місяців після кінця року.</param>
/// <param name="MinOffsetDays">Нижня межа.</param>
/// <param name="MaxOffsetDays">Верхня межа.</param>
public sealed record ProjectWindowSettingsView(int OffsetDays, bool YearEndAutoReopen, int MinOffsetDays, int MaxOffsetDays);

/// <summary>Нові системні налаштування вікна (попередній перегляд).</summary>
/// <param name="OffsetDays">Типове зміщення, днів.</param>
/// <param name="YearEndAutoReopen">Перемикач автоматичного повторного відкриття; <c>null</c> — не змінювати.</param>
public sealed record ProjectWindowSettingsInput(int OffsetDays, bool? YearEndAutoReopen = null);

/// <summary>Запит збереження системних налаштувань вікна.</summary>
/// <param name="OffsetDays">Типове зміщення, днів.</param>
/// <param name="YearEndAutoReopen">Перемикач автоматичного повторного відкриття; <c>null</c> — не змінювати.</param>
/// <param name="Reason">Причина; обов'язкова (іде в журнали проєктів, число яких зафіксовано).</param>
public sealed record SaveProjectWindowSettingsRequest(int OffsetDays, bool? YearEndAutoReopen, string Reason);

/// <summary>Проєкт, якого торкається зміна системного типового.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="WindowEndsAtBeforeUtc">Кінець вікна до.</param>
/// <param name="WindowEndsAtAfterUtc">Кінець вікна після (для зафіксованих — той самий).</param>
public sealed record ProjectWindowSettingsProject(int ProjectId, string Code, DateTime WindowEndsAtBeforeUtc, DateTime WindowEndsAtAfterUtc);

/// <summary>Шаблон, власне вікно якого стало б ширшим за нове вікно проєкту «як у системі», — збереження відмовляє.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="ProjectTemplateId">Рядок шаблону в проєкті.</param>
/// <param name="TemplateId">Шаблон.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="WindowOffsetDays">Власне зміщення шаблону.</param>
public sealed record ProjectWindowSettingsBlockingTemplate(
    int ProjectId, string ProjectCode, int ProjectTemplateId, int TemplateId, string TemplateCode, int WindowOffsetDays);

/// <summary>Попередній перегляд (і результат) зміни системного типового.</summary>
/// <param name="Current">Налаштування зараз (у відповіді збереження — уже нові).</param>
/// <param name="Moving">Проєкти «як у системі», рік яких НЕ завершився, — їхні вікна зсунуться.</param>
/// <param name="Frozen">Проєкти «як у системі» із завершеним роком — їхнє чинне число стане власним (не зсунуться).</param>
/// <param name="Blocking">Шаблони, ширші за нове вікно свого проєкту, — збереження відмовить, доки їх не звужено.</param>
public sealed record ProjectWindowSettingsPreview(
    ProjectWindowSettingsView Current,
    IReadOnlyList<ProjectWindowSettingsProject> Moving,
    IReadOnlyList<ProjectWindowSettingsProject> Frozen,
    IReadOnlyList<ProjectWindowSettingsBlockingTemplate> Blocking);

/// <summary>
/// ✎ project-window (етап 2, §5.2 пп. 5, 6): системне типове зміщення вікна (<c>Projects.WindowOffsetDays</c>) і перемикач
/// <c>Projects.YearEndAutoReopen</c>. Право — глобальне <c>Project.Manage</c> (рішення 13.12): те саме, що створює проєкти й політики періодів.
/// </summary>
/// <remarks>
/// Зміна зміщення: (а) шаблон із власним зміщенням, ширшим за нове вікно проєкту «як у системі», — відмова з переліком
/// (те саме правило й ключ, що в зміні вікна одного проєкту); (б) проєкти із завершеним роком отримують чинне число як
/// власне — з рядком <c>doc.ProjectWindowChange</c> і <c>aud.StructureChange</c> на кожен. Станів періодів запит не
/// веде: рухаються лише проєкти, рік яких не завершився, а вікно діє на стани тільки після кінця року — тож зміна числа
/// сама жодного стану не зрушує; переходи від годинника лишаються задачі станів (<c>PeriodStateJob</c>).
/// </remarks>
public sealed class ProjectWindowSettingsHandlers(
    IProjectWindowStore store,
    IProjectWindowDefaults defaults,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string UpdatedEventType = "ProjectWindowSettingsUpdated";

    /// <summary>Початок причини в журналах проєкту, число якого зафіксовано; далі — причина адміністратора.</summary>
    public const string FreezeReason = "System window default changed: ended year keeps its window";

    /// <summary>
    /// Тип сутності в журналі структурних змін для зафіксованого проєкту — той самий, що в зміні вікна одного проєкту.
    /// ⚠ Літерал у цьому файлі: сторож нічних типів (<c>NightlyGlobalStructureTypesTests</c>) розв'язує константу в
    /// файлі писача.
    /// </summary>
    public const string FreezeAuditEntityType = "Project";

    /// <summary>Операція в журналі структурних змін для зафіксованого проєкту.</summary>
    public const string FreezeAuditOperation = "ChangeWindow";

    /// <summary>Найбільша довжина причини: разом із <see cref="FreezeReason"/> вона вміщається в журнал вікна.</summary>
    public const int MaxReasonLength = 300;

    /// <summary>Поточні налаштування.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectWindowSettingsView> GetAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return await ReadAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Попередній перегляд.</summary>
    /// <param name="input">Нові значення.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectWindowSettingsPreview> PreviewAsync(ProjectWindowSettingsInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        Ensure(input.OffsetDays);

        return Redact((await PlanAsync(input.OffsetDays, clock.UtcNow, ct).ConfigureAwait(false)).Preview, profile);
    }

    /// <summary>
    /// Зберігає. Проєкти «як у системі» із завершеним роком отримують чинне число як власне — тією самою транзакцією.
    /// </summary>
    /// <param name="request">Нові значення й причина.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectWindowSettingsPreview> SaveAsync(SaveProjectWindowSettingsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        Ensure(request.OffsetDays);

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > MaxReasonLength)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина зміни вікна обов'язкова, до {MaxReasonLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.windowReasonRequired",
                    ["max"] = MaxReasonLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        var freezeReason = $"{FreezeReason}. {reason}";
        ProjectWindowSettingsPreview? result = null;
        await uow.ExecuteInTransactionAsync(async token =>
        {
            var now = clock.UtcNow;
            var plan = await PlanAsync(request.OffsetDays, now, token).ConfigureAwait(false);
            var current = plan.Preview.Current;

            // ⛔ Шаблон ширший за нове вікно свого проєкту — те саме правило, що в зміні вікна одного проєкту.
            if (plan.Preview.Blocking.Count > 0)
            {
                throw Wider(RedactBlocking(plan.Preview.Blocking, profile));
            }

            // ⛔ Рік завершився — вікно не рухається: чинне (старе системне) число стає власним (§5.2 п. 5, рішення 5-A).
            foreach (var frozen in plan.Freeze)
            {
                var project = frozen.Project;
                project.ChangeWindowOffset(current.OffsetDays);
                store.AddChange(new ProjectWindowChange(
                    project.Id, null, current.OffsetDays, freezeReason, profile.UserId, now));

                await audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        now,
                        // ⚠ Нуль, як у зміні вікна проєкту: вікно — налаштування проєкту, не версії шаблону (B74).
                        TemplateVersionId: 0,
                        EntityType: FreezeAuditEntityType,
                        EntityId: project.Id,
                        ChangeClass: ChangeClass.Guarded,
                        Operation: FreezeAuditOperation,
                        OldJson: JsonSerializer.Serialize(new
                        {
                            windowOffsetDays = (int?)null,
                            effectiveWindowOffsetDays = current.OffsetDays,
                            windowEndsAtUtc = frozen.Row.WindowEndsAtBeforeUtc,
                        }),
                        NewJson: JsonSerializer.Serialize(new
                        {
                            windowOffsetDays = (int?)current.OffsetDays,
                            effectiveWindowOffsetDays = current.OffsetDays,
                            windowEndsAtUtc = frozen.Row.WindowEndsAtAfterUtc,
                            systemOffsetDays = request.OffsetDays,
                        }),
                        ChangeReason: freezeReason,
                        ChangedByUserId: profile.UserId,
                        CorrelationId: currentUser.CorrelationId),
                    token).ConfigureAwait(false);
            }

            await store.WriteSettingAsync(
                ProjectWindowSettings.OffsetDaysKey, request.OffsetDays.ToString(CultureInfo.InvariantCulture),
                "Default project window offset after the project year, days", profile.UserId, now, token)
                .ConfigureAwait(false);
            if (request.YearEndAutoReopen is { } flag)
            {
                await store.WriteSettingAsync(
                    ProjectWindowSettings.YearEndAutoReopenKey, flag ? "1" : "0",
                    "Reopen closed months automatically after the project year ends (1/0)", profile.UserId, now, token)
                    .ConfigureAwait(false);
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, UpdatedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        offsetDays = request.OffsetDays,
                        previousOffsetDays = current.OffsetDays,
                        yearEndAutoReopen = request.YearEndAutoReopen ?? current.YearEndAutoReopen,
                        previousYearEndAutoReopen = current.YearEndAutoReopen,
                        frozenProjectIds = plan.Freeze.Select(f => f.Project.Id).ToArray(),
                        reason,
                    }),
                    profile.UserId, currentUser.CorrelationId),
                token).ConfigureAwait(false);

            await uow.SaveChangesAsync(token).ConfigureAwait(false);
            result = Redact(plan.Preview, profile) with
            {
                Current = current with
                {
                    OffsetDays = request.OffsetDays,
                    YearEndAutoReopen = request.YearEndAutoReopen ?? current.YearEndAutoReopen,
                },
            };
        }, ct).ConfigureAwait(false);

        // ⚠ Після коміту: кеш типових на цьому вузлі скидається одразу (інші вузли — за строком кешу).
        defaults.Invalidate();

        return result!;
    }

    private static ConcurrencyConflictException Wider(IReadOnlyList<ProjectWindowSettingsBlockingTemplate> blocking)
        => new(
            "ECR-PRD-0409",
            "Вікно шаблонів ширше за нове вікно проєкту: спершу звузьте їх.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0409.templateWindowWider",
                ["templates"] = string.Join(", ", blocking.Select(b => $"{b.ProjectCode}: {b.TemplateCode}")),
                ["widerTemplates"] = blocking,
            });

    /// <summary>
    /// ⛔ S-1 (аудит 17.12): проєкти, яких користувач не бачить (<see cref="ProjectVisibility.IsVisible"/>), не називаються ні
    /// ідентифікатором, ні кодом — лише одним рядком-лічильником <c>+N</c> (ідентифікатор 0) у кінці кожного переліку. Що
    /// блокує й що рухається, не змінюється: рядок-лічильник у <c>Blocking</c> так само вимикає збереження.
    /// </summary>
    private static ProjectWindowSettingsPreview Redact(ProjectWindowSettingsPreview preview, AccessProfile profile)
        => preview with
        {
            Moving = RedactProjects(preview.Moving, profile),
            Frozen = RedactProjects(preview.Frozen, profile),
            Blocking = RedactBlocking(preview.Blocking, profile),
        };

    private static List<ProjectWindowSettingsProject> RedactProjects(
        IReadOnlyList<ProjectWindowSettingsProject> rows, AccessProfile profile)
    {
        var visible = rows.Where(r => ProjectVisibility.IsVisible(profile, r.ProjectId)).ToList();
        var hidden = rows.Count - visible.Count;
        if (hidden > 0)
        {
            var rest = rows.Where(r => !ProjectVisibility.IsVisible(profile, r.ProjectId)).ToList();
            visible.Add(new ProjectWindowSettingsProject(
                0, HiddenCode(hidden), rest.Max(r => r.WindowEndsAtBeforeUtc), rest.Max(r => r.WindowEndsAtAfterUtc)));
        }

        return visible;
    }

    private static List<ProjectWindowSettingsBlockingTemplate> RedactBlocking(
        IReadOnlyList<ProjectWindowSettingsBlockingTemplate> rows, AccessProfile profile)
    {
        var visible = rows.Where(r => ProjectVisibility.IsVisible(profile, r.ProjectId)).ToList();
        var rest = rows.Where(r => !ProjectVisibility.IsVisible(profile, r.ProjectId)).ToList();
        if (rest.Count > 0)
        {
            visible.Add(new ProjectWindowSettingsBlockingTemplate(
                0, HiddenCode(rest.Select(r => r.ProjectId).Distinct().Count()), 0, 0, HiddenCode(rest.Count),
                rest.Max(r => r.WindowOffsetDays)));
        }

        return visible;
    }

    /// <summary>Підпис рядка-лічильника невидимих проєктів (S-1): <c>+N</c>.</summary>
    /// <param name="count">Скільки приховано.</param>
    public static string HiddenCode(int count) => "+" + count.ToString(CultureInfo.InvariantCulture);

    private async Task<ProjectWindowSettingsView> ReadAsync(CancellationToken ct)
    {
        var offset = ProjectWindowSettings.Parse(
            await store.ReadSettingAsync(ProjectWindowSettings.OffsetDaysKey, ct).ConfigureAwait(false));
        var flag = ProjectWindowSettings.ParseFlag(
            await store.ReadSettingAsync(ProjectWindowSettings.YearEndAutoReopenKey, ct).ConfigureAwait(false));
        return new ProjectWindowSettingsView(offset, flag, ProjectWindowSettings.MinOffsetDays, ProjectWindowSettings.MaxOffsetDays);
    }

    /// <summary>Спільний розрахунок для перегляду й збереження: перегляд = те, що потім зробить збереження.</summary>
    private async Task<SettingsPlan> PlanAsync(int newOffset, DateTime now, CancellationToken ct)
    {
        var current = await ReadAsync(ct).ConfigureAwait(false);
        var projects = await store.ListInheritingProjectsAsync(ct).ConfigureAwait(false);
        var changed = newOffset != current.OffsetDays;

        var resolve = windowResolver.OrDefault();
        var moving = new List<ProjectWindowSettingsProject>();
        var frozen = new List<ProjectWindowSettingsProject>();
        var freeze = new List<(Project Project, ProjectWindowSettingsProject Row)>();
        var movingOffsets = new Dictionary<int, (Project Project, int OffsetDays)>();
        foreach (var project in projects)
        {
            var facts = ProjectWindowFacts.Of(project);
            var before = resolve.Resolve(facts, current.OffsetDays);
            if (before.YearEndUtc <= now)
            {
                var row = new ProjectWindowSettingsProject(project.Id, project.Code, before.EndsAtUtc, before.EndsAtUtc);
                frozen.Add(row);
                if (changed)
                {
                    freeze.Add((project, row));
                }

                continue;
            }

            var after = resolve.Resolve(facts, newOffset);
            moving.Add(new ProjectWindowSettingsProject(project.Id, project.Code, before.EndsAtUtc, after.EndsAtUtc));
            if (!changed)
            {
                continue;
            }

            // Архівований проєкт не редагується (і його шаблон не звузити) — він зміни не блокує.
            if (project.Status != ProjectStatus.Archived)
            {
                movingOffsets[project.Id] = (project, after.OffsetDays);
            }
        }

        var blocking = new List<ProjectWindowSettingsBlockingTemplate>();
        if (movingOffsets.Count > 0)
        {
            foreach (var row in await store.ListInheritingTemplateOffsetsAsync(ct).ConfigureAwait(false))
            {
                if (movingOffsets.TryGetValue(row.ProjectId, out var target) && row.WindowOffsetDays > target.OffsetDays)
                {
                    blocking.Add(new ProjectWindowSettingsBlockingTemplate(
                        row.ProjectId, target.Project.Code, row.ProjectTemplateId, row.TemplateId, row.TemplateCode,
                        row.WindowOffsetDays));
                }
            }
        }

        return new SettingsPlan(new ProjectWindowSettingsPreview(current, moving, frozen, blocking), freeze);
    }

    private static void Ensure(int offsetDays)
    {
        if (offsetDays < ProjectWindowSettings.MinOffsetDays || offsetDays > ProjectWindowSettings.MaxOffsetDays)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Зміщення вікна — від {ProjectWindowSettings.MinOffsetDays} до {ProjectWindowSettings.MaxOffsetDays} днів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.windowOffsetOutOfRange",
                    ["min"] = ProjectWindowSettings.MinOffsetDays.ToString(CultureInfo.InvariantCulture),
                    ["max"] = ProjectWindowSettings.MaxOffsetDays.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <param name="Preview">Те, що показує перегляд.</param>
    /// <param name="Freeze">Проєкти, число яких фіксується (порожньо, якщо зміщення не змінилось).</param>
    private sealed record SettingsPlan(
        ProjectWindowSettingsPreview Preview,
        IReadOnlyList<(Project Project, ProjectWindowSettingsProject Row)> Freeze);
}
