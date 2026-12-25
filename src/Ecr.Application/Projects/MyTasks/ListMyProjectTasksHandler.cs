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
using Ecr.Domain.ValueObjects;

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
/// може АКТИВУВАТИ чернетку на вкладці, куди веде посилання (<see cref="ActsOnLifecycle"/>). Той самий адресат, що й у
/// листів «чернетку створено» / «нагадування», — канал «Мої завдання» замість пошти; отримувач без права дії завдання не
/// бачить (завдання, яке не можна виконати, — шум).
/// (2) <see cref="ProjectTaskKind.ArchiveSheets"/> — тим, хто діє на вкладці «Lifecycle» (<see cref="ActsOnLifecycle"/>) і
/// бачить усі документи проєкту: рівно ті, кому відкрита панель готовності року (посилання веде туди). Подавачам і погоджувачам окремих рядків не додаємо: відхилені
/// аркуші вже в їхньому «Повернуто на доопрацювання», подані — у «До погодження» погоджувача; а «хто мав би подати»
/// чернетку, якої ніхто не подавав, системі невідомо.
/// (3) <see cref="ProjectTaskKind.AssignYearSource"/> — тим, хто може ПРИЗНАЧИТИ джерело на екрані потоку
/// (<see cref="AssignsYearSource"/>): <c>Calculation.View</c> (сторінка «Зовнішні розрахунки») і обидва права запису року
/// (<c>Integration.Manage</c> і <c>Calculation.ManageSourceBinding</c> — як <c>CalcSubjectService</c> і <c>canWrite</c>
/// сторінки), плюс видимий проєкт прив'язки (запис року приймає лише видимий проєкт). <c>Project.Manage</c> тут не
/// потрібне: джерело призначає адміністратор потоків, а не керівник проєкту.
/// (4) <see cref="ProjectTaskKind.SourceProjectNoSuccessor"/> (✎ §7.7) — тим самим, що й (3), плюс видимий торішній
/// проєкт-джерело: активний потік, чий ОСТАННІЙ рік із джерелом — поточний чи минулий, а проєкт-джерело того року не має
/// наступника, тож перехід року запис на новий рік не створив. Час — <see cref="IsNewYearDue"/>. Наступник є, а запису
/// немає — це (3) на наступника. Потік, уже показаний у (3) на той самий рік, удруге не показується.
/// </para>
/// <para>
/// ⛔ Правило лейну: завдання показується, лише якщо сторінку посилання користувач відкриє без 403. Права сторінки — як у
/// клієнтській охороні маршруту (<c>can</c> читає глобальні права профілю, <c>me.permissions</c>), тому вони перевіряються
/// через <see cref="PermissionCheck.IsGranted"/>, а не в проєкті (літерали — для сторожа ФВ-6.14).
/// </para>
/// <para>
/// ⚠ Правила — чинні, нових немає: архів — <see cref="ArchiveReadinessRule"/> над <see cref="IArchiveReadinessStore.ReadAsync"/>
/// (знятий з очікування аркуш не рахується; версія без подання — фінальна); вікно — резолвер вікна проєкту; джерело —
/// «потік читає документи (є запис на інший рік), а на рік проєкту запису немає».
/// </para>
/// <para>
/// ⚠ Продуктивність: проєкти — один запит; потоки без джерела — один запит на всі керовані
/// проєкти; останні роки джерел — ще один запит. Розв'язувач
/// отримувачів і факти готовності — на проєкт, тому лише для
/// проєктів, що вже пройшли перевірки в пам'яті, і не більше <see cref="MaxRecipientChecks"/> / <see cref="MaxArchiveChecks"/>
/// за запит; відповідь каже, скількох із усіх (<see cref="ProjectTasksDto.ActivationPart"/>, <see cref="ProjectTasksDto.ArchivePart"/>).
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

    /// <summary>Скільки чернеток перевіряється розв'язувачем отримувачів за запит.</summary>
    public const int MaxRecipientChecks = 20;

    /// <summary>Скільки проєктів із закритим вікном оцінюється на готовність до архіву за запит.</summary>
    public const int MaxArchiveChecks = 10;

    /// <summary>Право керування проєктом.</summary>
    public const string ManagePermission = "Project.Manage";

    /// <summary>Право маршруту вкладок проєкту (<c>/projects/:id/*</c>, охорона маршруту клієнта).</summary>
    public const string ProjectRoutePermission = "Period.Configure";

    /// <summary>Право читання, яке вимагають перелік проєктів і календар вкладки (<c>GET /projects</c>, <c>…/periods</c>).</summary>
    public const string DocumentViewPermission = "Document.View";

    /// <summary>Право сторінки «Зовнішні розрахунки».</summary>
    public const string CalculationViewPermission = "Calculation.View";

    /// <summary>Права запису проєкту-джерела на рік (обидва).</summary>
    public static readonly IReadOnlyList<string> SourceYearWritePermissions = ["Integration.Manage", "Calculation.ManageSourceBinding"];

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

        var projects = await store.ListProjectsAsync(int.MaxValue, ct).ConfigureAwait(false);
        var items = new List<ProjectTaskItemDto>();

        var activationPart = await AddActivationsAsync(items, projects, profile, userId, ct).ConfigureAwait(false);
        var archivePart = await AddArchiveSheetsAsync(items, projects, profile, ct).ConfigureAwait(false);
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
            return new ProjectTasksDto(page, FormatCursor(KindOrder(last.Kind), last.ProjectId), archivePart, activationPart);
        }

        return new ProjectTasksDto(ordered, null, archivePart, activationPart);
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

    /// <summary>
    /// Чи відкриє користувач вкладку «Lifecycle» проєкту й чи діють на ній кнопки керування (Activate, панель готовності):
    /// охорона маршруту (<see cref="ProjectRoutePermission"/>, глобально), проєкт у переліку й календар
    /// (<see cref="DocumentViewPermission"/> у проєкті), кнопки — <c>Project.Manage</c> глобально (як <c>can</c> вкладки) і
    /// керування проєктом (<see cref="Manages"/>, як сервер активації).
    /// </summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="projectId">Проєкт.</param>
    public static bool ActsOnLifecycle(AccessProfile profile, int projectId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return PermissionCheck.IsGranted(profile, "Period.Configure")
               && PermissionCheck.IsGranted(profile, "Project.Manage")
               && PermissionCheck.IsGrantedIn(profile, DocumentViewPermission, projectId)
               && Manages(profile, projectId);
    }

    /// <summary>
    /// Чи може користувач призначити проєкт-джерело на рік потоку проєкту: сторінка (<see cref="CalculationViewPermission"/>),
    /// обидва права запису (<see cref="SourceYearWritePermissions"/>) і видимий проєкт без заборони.
    /// </summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="projectId">Проєкт прив'язки (його ставлять джерелом року).</param>
    public static bool AssignsYearSource(AccessProfile profile, int projectId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return PermissionCheck.IsGranted(profile, "Calculation.View")
               && PermissionCheck.IsGranted(profile, "Integration.Manage")
               && PermissionCheck.IsGranted(profile, "Calculation.ManageSourceBinding")
               && ProjectVisibility.IsVisible(profile, projectId)
               && !profile.DeniesProject(projectId);
    }

    private async Task<ListPart?> AddActivationsAsync(
        List<ProjectTaskItemDto> items, IReadOnlyList<MyTaskProject> projects, AccessProfile profile, int userId,
        CancellationToken ct)
    {
        var drafts = projects
            .Where(p => p.Status == ProjectStatus.Draft
                        && p.PredecessorProjectId is not null
                        && ActsOnLifecycle(profile, p.Id))
            .ToList();

        // Each draft costs several queries, and the block is read whenever My tasks opens.
        foreach (var draft in drafts.Take(MaxRecipientChecks))
        {
            // ⚠ Отримувачі — попередника, як у листів переходу року (перелік копіюється на наступника разом із ним).
            var resolved = await recipients.ResolveAsync(draft.PredecessorProjectId!.Value, ct).ConfigureAwait(false);
            if (resolved.Users.Any(u => u.UserId == userId && u.MyTasks))
            {
                items.Add(new ProjectTaskItemDto(
                    ProjectTaskKind.ActivateProject, draft.Id, draft.Code, draft.PeriodStart.Year, 0, 0, 0, null, null));
            }
        }

        return ListPart.Of(Math.Min(drafts.Count, MaxRecipientChecks), drafts.Count);
    }

    private async Task<ListPart?> AddArchiveSheetsAsync(
        List<ProjectTaskItemDto> items, IReadOnlyList<MyTaskProject> projects, AccessProfile profile, CancellationToken ct)
    {
        var now = clock.UtcNow;

        // ⚠ Межа «рік закінчився» — з запасом на добу (пояс майданчика), як у завдання автоматичної позначки; точне
        // «вікно закрите» — резолвер нижче.
        var yearEnded = DateOnly.FromDateTime(now).AddDays(1);
        var ended = 0;
        foreach (var project in projects.Where(p => p.Status == ProjectStatus.Active && p.PeriodEnd < yearEnded))
        {
            // ⛔ Як у панелі готовності: керування проєктом і видимість УСІХ його документів.
            if (!ActsOnLifecycle(profile, project.Id) || !profile.SeesDocumentsOf(project.Id))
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

            // The check of a project reads all of its sheets, so the block does ten; the answer says of how many.
            if (++ended > MaxArchiveChecks)
            {
                continue;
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
            if (evaluated.Returned.Count > 0 || evaluated.SubmittedNotApproved.Count > 0)
            {
                items.Add(new ProjectTaskItemDto(
                    ProjectTaskKind.ArchiveSheets, project.Id, project.Code, project.PeriodStart.Year,
                    evaluated.Returned.Count, evaluated.SubmittedNotApproved.Count, 0, null, null));
            }
        }

        return ListPart.Of(Math.Min(ended, MaxArchiveChecks), ended);
    }

    private async Task AddYearSourcesAsync(
        List<ProjectTaskItemDto> items, IReadOnlyList<MyTaskProject> projects, AccessProfile profile, CancellationToken ct)
    {
        // ⛔ Без прав сторінки й запису року — жодного звернення до сховища (обидва види джерела).
        if (!PermissionCheck.IsGranted(profile, "Calculation.View")
            || !PermissionCheck.IsGranted(profile, "Integration.Manage")
            || !PermissionCheck.IsGranted(profile, "Calculation.ManageSourceBinding"))
        {
            return;
        }

        // Лише проєкти на один календарний рік: запис джерела — на рік.
        var managed = projects
            .Where(p => p.PeriodStart.Year == p.PeriodEnd.Year && AssignsYearSource(profile, p.Id))
            .ToDictionary(p => p.Id);

        var missing = new List<MyTaskMissingSource>();
        if (managed.Count > 0)
        {
            missing.AddRange(await store
                .ListMissingYearSourcesAsync(
                    managed.Values.ToDictionary(p => p.Id, p => (short)p.PeriodStart.Year), int.MaxValue, ct)
                .ConfigureAwait(false));
        }

        var orphans = await AddLastYearSourcesAsync(missing, managed, profile, ct).ConfigureAwait(false);

        foreach (var group in missing.Where(r => managed.ContainsKey(r.ProjectId)).GroupBy(r => r.ProjectId))
        {
            var project = managed[group.Key];
            items.Add(SourceItem(
                ProjectTaskKind.AssignYearSource, project.Id, project.Code, project.PeriodStart.Year,
                [.. group.Select(r => (r.CalcSubjectId, r.CalcSubjectCode))]));
        }

        // Потік уже в «призначити джерело» на той самий рік (прив'язаний до проєкту нового року) — другого рядка немає.
        var covered = missing
            .Where(r => managed.ContainsKey(r.ProjectId))
            .Select(r => (r.CalcSubjectId, managed[r.ProjectId].PeriodStart.Year))
            .ToHashSet();
        foreach (var group in orphans
                     .Where(r => !covered.Contains((r.CalcSubjectId, r.Year + 1)))
                     .GroupBy(r => r.SourceProjectId))
        {
            var first = group.First();
            items.Add(SourceItem(
                ProjectTaskKind.SourceProjectNoSuccessor, first.SourceProjectId, first.SourceProjectCode,
                group.Max(r => r.Year) + 1, [.. group.Select(r => (r.CalcSubjectId, r.CalcSubjectCode))]));
        }
    }

    /// <summary>
    /// ✎ §7.7: потоки, у яких на новий рік джерела немає, бо торішній проєкт-джерело не має наступника. Наступник є
    /// (запис року не скопіювався або його прибрали) — потік додається до <paramref name="missing"/> як «призначити
    /// джерело» на наступника; немає — повертається як «без наступника», щойно настав час переходу року (див. правило
    /// <see cref="IsNewYearDue"/>).
    /// </summary>
    private async Task<List<MyTaskLastYearSource>> AddLastYearSourcesAsync(
        List<MyTaskMissingSource> missing, Dictionary<int, MyTaskProject> managed, AccessProfile profile, CancellationToken ct)
    {
        var now = clock.UtcNow;

        // ⚠ Новий рік — поточний або наступний (пояс майданчика — нижче): давніші «останні роки» — покинуті потоки, не
        // перехід року.
        var year = DateOnly.FromDateTime(now).Year;
        var rows = await store
            .ListLastYearSourcesAsync((short)(year - 1), (short)year, int.MaxValue, ct)
            .ConfigureAwait(false);

        var orphans = new List<MyTaskLastYearSource>();
        foreach (var row in rows)
        {
            var newYear = row.Year + 1;

            // Проєкт-джерело сам покриває новий рік (багаторічний) — наступник не очікується.
            if (row.SourcePeriodEnd.Year > row.Year)
            {
                continue;
            }

            if (row.SuccessorProjectId is { } successorId)
            {
                if (managed.TryGetValue(successorId, out var successor) && successor.PeriodStart.Year == newYear)
                {
                    missing.Add(new MyTaskMissingSource(successorId, row.CalcSubjectId, row.CalcSubjectCode));
                }

                continue;
            }

            if (AssignsYearSource(profile, row.SourceProjectId) && IsNewYearDue(row, now))
            {
                orphans.Add(row);
            }
        }

        return orphans;
    }

    /// <summary>
    /// ⛔ Правило «настав новий рік» (§7.7 + завдання переходу року, <see cref="ProjectRolloverRunner"/>): перехід року
    /// проєкту-джерела вже відбувся або пропущений — є рядок <c>doc.ProjectRollover</c> (чернетку створено й видалено,
    /// проєкт на рік уже є вручну, пропущено, збій), — або новий рік уже почався в поясі майданчика проєкту-джерела (перехід
    /// вимкнено чи до випередження N завдання не дійшло). До того наступник ще може з'явитися сам — завдання було б шумом.
    /// </summary>
    private static bool IsNewYearDue(MyTaskLastYearSource row, DateTime utcNow)
    {
        if (row.RolloverRecorded)
        {
            return true;
        }

        var utc = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        var local = SiteTimeZone.TryCreate(row.SourceTimeZoneId, out var zone)
            ? TimeZoneInfo.ConvertTimeFromUtc(utc, zone.ToTimeZoneInfo())
            : utc;
        return DateOnly.FromDateTime(local) >= new DateOnly(row.Year + 1, 1, 1);
    }

    private static ProjectTaskItemDto SourceItem(
        string kind, int projectId, string projectCode, int year, IReadOnlyList<(int Id, string Code)> streams)
    {
        var distinct = streams.DistinctBy(s => s.Id).ToList();
        var single = distinct.Count == 1 ? distinct[0] : ((int Id, string Code)?)null;
        return new ProjectTaskItemDto(kind, projectId, projectCode, year, 0, 0, distinct.Count, single?.Id, single?.Code);
    }

    private static int KindOrder(string kind) => kind switch
    {
        ProjectTaskKind.ActivateProject => 1,
        ProjectTaskKind.ArchiveSheets => 2,
        ProjectTaskKind.AssignYearSource => 3,
        _ => 4,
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
            && kind is >= 1 and <= 4)
        {
            return (kind, projectId);
        }

        throw EditAssignmentAccess.Invalid(
            "err.ECR-REQ-0422.projectTasksCursorInvalid", "Курсор блоку «Завдання проєктів» недійсний.");
    }
}
