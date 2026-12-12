// src/Ecr.Application/Projects/ProjectWindowSettingsHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects;

/// <summary>Системні налаштування вікна проєктів.</summary>
/// <param name="OffsetDays">Типове зміщення вікна, днів.</param>
/// <param name="YearEndAutoReopen">Автоматичне повторне відкриття місяців після кінця року.</param>
/// <param name="MinOffsetDays">Нижня межа.</param>
/// <param name="MaxOffsetDays">Верхня межа.</param>
public sealed record ProjectWindowSettingsView(int OffsetDays, bool YearEndAutoReopen, int MinOffsetDays, int MaxOffsetDays);

/// <summary>Нові системні налаштування вікна.</summary>
/// <param name="OffsetDays">Типове зміщення, днів.</param>
/// <param name="YearEndAutoReopen">Перемикач автоматичного повторного відкриття; <c>null</c> — не змінювати.</param>
public sealed record ProjectWindowSettingsInput(int OffsetDays, bool? YearEndAutoReopen = null);

/// <summary>Проєкт, якого торкається зміна системного типового.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="WindowEndsAtBeforeUtc">Кінець вікна до.</param>
/// <param name="WindowEndsAtAfterUtc">Кінець вікна після (для зафіксованих — той самий).</param>
public sealed record ProjectWindowSettingsProject(int ProjectId, string Code, DateTime WindowEndsAtBeforeUtc, DateTime WindowEndsAtAfterUtc);

/// <summary>Попередній перегляд зміни системного типового.</summary>
/// <param name="Current">Налаштування зараз.</param>
/// <param name="Moving">Проєкти «як у системі», рік яких НЕ завершився, — їхні вікна зсунуться.</param>
/// <param name="Frozen">Проєкти «як у системі» із завершеним роком — їхнє чинне число стане власним (не зсунуться).</param>
public sealed record ProjectWindowSettingsPreview(
    ProjectWindowSettingsView Current,
    IReadOnlyList<ProjectWindowSettingsProject> Moving,
    IReadOnlyList<ProjectWindowSettingsProject> Frozen);

/// <summary>
/// ✎ project-window (етап 2, §5.2 пп. 5, 6): системне типове зміщення вікна (<c>Projects.WindowOffsetDays</c>) і перемикач
/// <c>Projects.YearEndAutoReopen</c>. Право — те саме, що й інших системних налаштувань (<c>Security.ManageUsers</c>).
/// </summary>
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
    public const string Permission = "Security.ManageUsers";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string UpdatedEventType = "ProjectWindowSettingsUpdated";

    /// <summary>Причина рядка журналу вікна для проєкту, число якого зафіксовано.</summary>
    public const string FreezeReason = "System window default changed: ended year keeps its window";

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
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        Ensure(input.OffsetDays);

        var current = await ReadAsync(ct).ConfigureAwait(false);
        var projects = await store.ListInheritingProjectsAsync(ct).ConfigureAwait(false);
        return Plan(current, input.OffsetDays, projects, clock.UtcNow);
    }

    /// <summary>Зберігає. Проєкти «як у системі» із завершеним роком отримують чинне число як власне — тією ж транзакцією.</summary>
    /// <param name="input">Нові значення.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectWindowSettingsPreview> SaveAsync(ProjectWindowSettingsInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        Ensure(input.OffsetDays);

        ProjectWindowSettingsPreview? result = null;
        await uow.ExecuteInTransactionAsync(async token =>
        {
            var now = clock.UtcNow;
            var current = await ReadAsync(token).ConfigureAwait(false);
            var projects = await store.ListInheritingProjectsAsync(token).ConfigureAwait(false);
            var plan = Plan(current, input.OffsetDays, projects, now);

            // ⛔ Рік завершився — вікно не рухається: чинне (старе системне) число стає власним (§5.2 п. 5, рішення 5-A).
            if (input.OffsetDays != current.OffsetDays)
            {
                var frozen = plan.Frozen.Select(f => f.ProjectId).ToHashSet();
                foreach (var project in projects.Where(p => frozen.Contains(p.Id)))
                {
                    project.ChangeWindowOffset(current.OffsetDays);
                    store.AddChange(new ProjectWindowChange(
                        project.Id, null, current.OffsetDays, FreezeReason, profile.UserId, now));
                }
            }

            await store.WriteSettingAsync(
                ProjectWindowSettings.OffsetDaysKey, input.OffsetDays.ToString(CultureInfo.InvariantCulture),
                "Default project window offset after the project year, days", profile.UserId, now, token)
                .ConfigureAwait(false);
            if (input.YearEndAutoReopen is { } flag)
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
                        offsetDays = input.OffsetDays,
                        previousOffsetDays = current.OffsetDays,
                        yearEndAutoReopen = input.YearEndAutoReopen ?? current.YearEndAutoReopen,
                        previousYearEndAutoReopen = current.YearEndAutoReopen,
                        frozenProjectIds = input.OffsetDays != current.OffsetDays
                            ? plan.Frozen.Select(f => f.ProjectId).ToArray()
                            : [],
                    }),
                    profile.UserId, currentUser.CorrelationId),
                token).ConfigureAwait(false);

            await uow.SaveChangesAsync(token).ConfigureAwait(false);
            result = plan with
            {
                Current = current with
                {
                    OffsetDays = input.OffsetDays,
                    YearEndAutoReopen = input.YearEndAutoReopen ?? current.YearEndAutoReopen,
                },
            };
        }, ct).ConfigureAwait(false);

        // ⚠ Після коміту: кеш типових на цьому вузлі скидається одразу (інші вузли — за строком кешу).
        defaults.Invalidate();
        return result!;
    }

    private async Task<ProjectWindowSettingsView> ReadAsync(CancellationToken ct)
    {
        var offset = ProjectWindowSettings.Parse(
            await store.ReadSettingAsync(ProjectWindowSettings.OffsetDaysKey, ct).ConfigureAwait(false));
        var flag = ProjectWindowSettings.ParseFlag(
            await store.ReadSettingAsync(ProjectWindowSettings.YearEndAutoReopenKey, ct).ConfigureAwait(false));
        return new ProjectWindowSettingsView(offset, flag, ProjectWindowSettings.MinOffsetDays, ProjectWindowSettings.MaxOffsetDays);
    }

    private ProjectWindowSettingsPreview Plan(
        ProjectWindowSettingsView current, int newOffset, IReadOnlyList<Project> projects, DateTime now)
    {
        var resolve = windowResolver.OrDefault();
        var moving = new List<ProjectWindowSettingsProject>();
        var frozen = new List<ProjectWindowSettingsProject>();
        foreach (var project in projects)
        {
            var facts = ProjectWindowFacts.Of(project);
            var before = resolve.Resolve(facts, current.OffsetDays);
            if (before.YearEndUtc <= now)
            {
                frozen.Add(new ProjectWindowSettingsProject(project.Id, project.Code, before.EndsAtUtc, before.EndsAtUtc));
                continue;
            }

            var after = resolve.Resolve(facts, newOffset);
            moving.Add(new ProjectWindowSettingsProject(project.Id, project.Code, before.EndsAtUtc, after.EndsAtUtc));
        }

        return new ProjectWindowSettingsPreview(current, moving, frozen);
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
}
