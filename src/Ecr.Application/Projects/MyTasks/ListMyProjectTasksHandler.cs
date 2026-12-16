// src/Ecr.Application/Projects/MyTasks/ListMyProjectTasksHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Projects.Rollover;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Application.Projects.MyTasks;

/// <summary>
/// ✎ project-window (етап 6, §9 п.5; §14 р. 0.1): завдання проєктів у «Моїх завданнях» — «активувати проєкт РРРР»,
/// «подати/погодити аркуші для архівації», «призначити джерело на рік». Рахуються на льоту, як «До погодження» й
/// «Повернуто на доопрацювання»: збережених завдань немає, тож завдання зникає саме, щойно умову виконано.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Хто бачить (рішення лейну, звіт координатору):
/// (1) <see cref="ProjectTaskKind.ActivateProject"/> — чернетка з попередником (проєкт наступного року) і отримувач
/// сповіщень переходу року попередника з каналом «Мої завдання» (<see cref="ProjectRolloverRecipientResolver.ResolveAsync"/>:
/// перелік проєкту → системні типові → власник → носії ролей із <c>Project.Manage</c>; лише <c>MyTasks = 1</c>), який
/// знає проєкт-чернетку за роллю (<see cref="ProjectVisibility.IsKnownByRole"/>) і не має заборони на нього. Той самий
/// адресат, що й у листів «чернетку створено» / «нагадування», — канал «Мої завдання» замість пошти.
/// (2) <see cref="ProjectTaskKind.ArchiveSheets"/> — тим, хто керує проєктом (<c>Project.Manage</c> у проєкті й грант
/// <c>Manage</c>) і бачить усі його документи: рівно ті, кому відкрита панель готовності року (посилання веде туди), і
/// ті самі люди, що отримують лист «рік не готовий». Подавачам і погоджувачам окремих рядків не додаємо: відхилені
/// аркуші вже в їхньому «Повернуто на доопрацювання», подані — у «До погодження» погоджувача; а «хто мав би подати»
/// чернетку, якої ніхто не подавав, системі невідомо.
/// (3) <see cref="ProjectTaskKind.AssignYearSource"/> — тим, хто керує проєктом прив'язки потоку.
/// </para>
/// <para>
/// ⚠ Правила — чинні, нових немає: архів — <see cref="ArchiveReadinessRule"/> над <see cref="IArchiveReadinessStore.ReadAsync"/>
/// (знятий з очікування аркуш не рахується; версія без подання — фінальна); вікно — резолвер вікна проєкту; джерело —
/// «потік читає документи (є запис на інший рік), а на рік проєкту запису немає».
/// </para>
/// <para>
/// ⚠ Продуктивність: проєкти — один запит (<see cref="MaxProjects"/>); потоки без джерела — один запит на всі керовані
/// проєкти (<see cref="MaxSourceRows"/>). Розв'язувач отримувачів і факти готовності — на проєкт, тому лише для
/// проєктів, що вже пройшли перевірки в пам'яті, і не більше <see cref="MaxRecipientChecks"/> / <see cref="MaxArchiveChecks"/>
/// за запит.
/// </para>
/// </remarks>
public sealed class ListMyProjectTasksHandler(
    IMyProjectTasksStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    ProjectRolloverRecipientResolver recipients,
    IArchiveReadinessStore readiness,
    IClock clock,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null)
{
    /// <summary>Розмір сторінки за замовчуванням.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Найбільший розмір сторінки.</summary>
    public const int MaxLimit = 200;

    /// <summary>Скільки проєктів читається за запит.</summary>
    public const int MaxProjects = 2000;

    /// <summary>Скільки чернеток перевіряється розв'язувачем отримувачів за запит.</summary>
    public const int MaxRecipientChecks = 20;

    /// <summary>Скільки проєктів із закритим вікном оцінюється на готовність до архіву за запит.</summary>
    public const int MaxArchiveChecks = 10;

    /// <summary>Скільки рядків «потік без джерела» читається за запит.</summary>
    public const int MaxSourceRows = 1000;

    /// <summary>Право керування проєктом.</summary>
    public const string ManagePermission = "Project.Manage";

    private static readonly ProjectTasksDto Empty = new([], null);

    /// <summary>Сторінка блоку.</summary>
    /// <param name="limit">Розмір сторінки 1..200; <c>null</c> — 50.</param>
    /// <param name="cursor">Курсор попередньої відповіді; <c>null</c> — з початку.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectTasksDto> HandleAsync(int? limit, string? cursor, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var after = ParseCursor(cursor);

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // Симуляція «очима користувача» й технічний профіль інтеграції проєктами не керують — завдань немає.
        if (profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return Empty;
        }

        var projects = await store.ListProjectsAsync(MaxProjects, ct).ConfigureAwait(false);
        var items = new List<ProjectTaskItemDto>();

        await AddActivationsAsync(items, projects, profile, userId, ct).ConfigureAwait(false);
        await AddArchiveSheetsAsync(items, projects, profile, ct).ConfigureAwait(false);
        await AddYearSourcesAsync(items, projects, profile, ct).ConfigureAwait(false);

        var ordered = items
            .OrderBy(i => KindOrder(i.Kind))
            .ThenBy(i => i.ProjectId)
            .Where(i => after is null || (KindOrder(i.Kind), i.ProjectId).CompareTo(after.Value) > 0)
            .ToList();
        if (ordered.Count > take)
        {
            var page = ordered.Take(take).ToList();
            var last = page[^1];
            return new ProjectTasksDto(page, FormatCursor(KindOrder(last.Kind), last.ProjectId));
        }

        return new ProjectTasksDto(ordered, null);
    }

    /// <summary>Чи керує користувач проєктом: знає його за роллю, без заборони, право в проєкті й грант <c>Manage</c>.</summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="projectId">Проєкт.</param>
    public static bool Manages(AccessProfile profile, int projectId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return ProjectVisibility.IsKnownByRole(profile, projectId)
               && !profile.DeniesProject(projectId)
               && PermissionCheck.IsGrantedIn(profile, ManagePermission, projectId)
               && profile.LevelFor(ResourceKind.Project, projectId) >= GrantLevel.Manage;
    }

    private async Task AddActivationsAsync(
        List<ProjectTaskItemDto> items, IReadOnlyList<MyTaskProject> projects, AccessProfile profile, int userId,
        CancellationToken ct)
    {
        var drafts = projects
            .Where(p => p.Status == ProjectStatus.Draft
                        && p.PredecessorProjectId is not null
                        && ProjectVisibility.IsKnownByRole(profile, p.Id)
                        && !profile.DeniesProject(p.Id))
            .Take(MaxRecipientChecks);
        foreach (var draft in drafts)
        {
            // ⚠ Отримувачі — попередника, як у листів переходу року (перелік копіюється на наступника разом із ним).
            var resolved = await recipients.ResolveAsync(draft.PredecessorProjectId!.Value, ct).ConfigureAwait(false);
            if (resolved.Users.Any(u => u.UserId == userId && u.MyTasks))
            {
                items.Add(new ProjectTaskItemDto(
                    ProjectTaskKind.ActivateProject, draft.Id, draft.Code, draft.PeriodStart.Year, 0, 0, 0, null, null));
            }
        }
    }

    private async Task AddArchiveSheetsAsync(
        List<ProjectTaskItemDto> items, IReadOnlyList<MyTaskProject> projects, AccessProfile profile, CancellationToken ct)
    {
        var now = clock.UtcNow;

        // ⚠ Межа «рік закінчився» — з запасом на добу (пояс майданчика), як у завдання автоматичної позначки; точне
        // «вікно закрите» — резолвер нижче.
        var yearEnded = DateOnly.FromDateTime(now).AddDays(1);
        var checkedCount = 0;
        foreach (var project in projects.Where(p => p.Status == ProjectStatus.Active && p.PeriodEnd < yearEnded))
        {
            // ⛔ Як у панелі готовності: керування проєктом і видимість УСІХ його документів.
            if (!Manages(profile, project.Id) || !profile.SeesDocumentsOf(project.Id))
            {
                continue;
            }

            var window = await windowResolver
                .ResolveAsync(windowDefaults, new ProjectWindowFacts(
                    project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId), ct)
                .ConfigureAwait(false);
            if (now < window.EndsAtUtc)
            {
                continue;
            }

            if (checkedCount++ >= MaxArchiveChecks)
            {
                break;
            }

            ArchiveReadinessData data;
            try
            {
                data = await readiness.ReadAsync(project.Id, now, ct).ConfigureAwait(false);
            }
            finally
            {
                readiness.DiscardChanges();
            }

            var evaluated = ArchiveReadinessRule.Evaluate(new ArchiveReadinessFacts(now, window.EndsAtUtc, [], data));
            if (evaluated.NotSubmitted.Count > 0 || evaluated.SubmittedNotApproved.Count > 0)
            {
                items.Add(new ProjectTaskItemDto(
                    ProjectTaskKind.ArchiveSheets, project.Id, project.Code, project.PeriodStart.Year,
                    evaluated.NotSubmitted.Count, evaluated.SubmittedNotApproved.Count, 0, null, null));
            }
        }
    }

    private async Task AddYearSourcesAsync(
        List<ProjectTaskItemDto> items, IReadOnlyList<MyTaskProject> projects, AccessProfile profile, CancellationToken ct)
    {
        // Лише проєкти на один календарний рік: запис джерела — на рік.
        var managed = projects
            .Where(p => p.PeriodStart.Year == p.PeriodEnd.Year && Manages(profile, p.Id))
            .ToDictionary(p => p.Id);
        if (managed.Count == 0)
        {
            return;
        }

        var rows = await store
            .ListMissingYearSourcesAsync(
                managed.Values.ToDictionary(p => p.Id, p => (short)p.PeriodStart.Year), MaxSourceRows, ct)
            .ConfigureAwait(false);
        foreach (var group in rows.Where(r => managed.ContainsKey(r.ProjectId)).GroupBy(r => r.ProjectId))
        {
            var project = managed[group.Key];
            var streams = group.DistinctBy(r => r.CalcSubjectId).ToList();
            var single = streams.Count == 1 ? streams[0] : null;
            items.Add(new ProjectTaskItemDto(
                ProjectTaskKind.AssignYearSource, project.Id, project.Code, project.PeriodStart.Year, 0, 0,
                streams.Count, single?.CalcSubjectId, single?.CalcSubjectCode));
        }
    }

    private static int KindOrder(string kind) => kind switch
    {
        ProjectTaskKind.ActivateProject => 1,
        ProjectTaskKind.ArchiveSheets => 2,
        _ => 3,
    };

    private static string FormatCursor(int kind, int projectId)
        => string.Create(CultureInfo.InvariantCulture, $"{kind}.{projectId}");

    private static (int Kind, int ProjectId)? ParseCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return null;
        }

        var parts = cursor.Split('.');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var kind)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var projectId)
            && kind is >= 1 and <= 3)
        {
            return (kind, projectId);
        }

        throw EditAssignmentAccess.Invalid(
            "err.ECR-REQ-0422.projectTasksCursorInvalid", "Курсор блоку «Завдання проєктів» недійсний.");
    }
}
