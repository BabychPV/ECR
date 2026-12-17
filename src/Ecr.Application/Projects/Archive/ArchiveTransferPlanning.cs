using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Projects.Archive;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a, §10.3): збирає факти й складає план нічного перенесення
/// (<see cref="ArchiveTransferPlanner"/>). Лише читає: ні <c>doc.*</c>, ні <c>arc.*</c> не змінює.
/// </summary>
/// <remarks>
/// Готовність заархівованого проєкту — правило ручної кнопки (<see cref="ArchiveMode.Manual"/>, рішення власника П4): незакриті
/// (зокрема утримані річним вікном) місяці, винятки документів, подані-непогоджені; не подані аркуші не блокують. Факти
/// бази (готовність, межі, архівні періоди) читаються лише для років, що дійшли до розгляду.
/// ✎ restore-tails: рік із чекаючим запитом повернення (<see cref="IArchiveRestoreQueue"/>) — заблокований
/// (<see cref="ArchiveTransferBlocker.RestorePending"/>): і план диригента, і попередній перегляд його не переносять.
/// </remarks>
public sealed class ArchiveTransferPlanning(
    IArchiveTransferStore store,
    IArchiveReadinessStore readiness,
    IArchivedYearCheck archived,
    IProjectWindowStore settings,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    IArchiveRestoreQueue? restores = null)
{
    /// <summary>План на момент <paramref name="utcNow"/>.</summary>
    /// <param name="utcNow">Зараз (UTC).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ArchiveTransferPlan> PlanAsync(DateTime utcNow, CancellationToken ct)
    {
        var enabled = ProjectArchiveSettings.ParseTransferEnabled(
            await settings.ReadSettingAsync(ProjectArchiveSettings.TransferEnabledKey, ct).ConfigureAwait(false));
        var projects = await store.ListProjectsWithPeriodsAsync(ct).ConfigureAwait(false);
        IReadOnlyList<ArchiveRestoreRequest> pending = restores is null
            ? []
            : await restores.ListPendingAsync(ct).ConfigureAwait(false);
        var restoring = pending
            .GroupBy(r => r.Year)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<int>)g.Select(r => r.ProjectId).Distinct().ToList());

        var windows = new Dictionary<int, ProjectWindow>();
        foreach (var project in projects)
        {
            windows[project.Id] = await windowResolver
                .ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct)
                .ConfigureAwait(false);
        }

        var facts = new List<ArchiveTransferYearFacts>();
        var byYear = projects
            .SelectMany(p => p.Periods.Select(x => x.PeriodKeyValue / 100).Distinct().Select(year => (Year: year, Project: p)))
            .GroupBy(t => t.Year)
            .OrderBy(g => g.Key);
        foreach (var group in byYear)
        {
            var members = group.Select(t => t.Project).ToList();
            if (!ArchiveTransferPlanner.IsConsidered(members.Select(p => Facts(p, windows[p.Id], utcNow, []))))
            {
                continue;
            }

            var full = new List<ArchiveTransferProjectFacts>();
            foreach (var project in members)
            {
                IReadOnlyList<ArchiveBlocker> blockers = [];
                if (project.Status == ProjectStatus.Archived)
                {
                    var window = windows[project.Id];
                    var open = ProjectArchiving.AdvanceAndListOpen(project, utcNow, window);
                    var data = await readiness.ReadAsync(project.Id, utcNow, ct).ConfigureAwait(false);
                    blockers = ArchiveReadinessRule
                        .Evaluate(new ArchiveReadinessFacts(utcNow, window.EndsAtUtc, open, data))
                        .Blockers(ArchiveMode.Manual);
                }

                full.Add(Facts(project, windows[project.Id], utcNow, blockers));
            }

            IReadOnlyCollection<int> bounds = [];
            IReadOnlyCollection<int> archivedKeys = [];
            if (ArchiveTransferPlanner.RangeOf(group.Key, full.Select(f => f.PeriodKind)) is { } range)
            {
                bounds = await store
                    .PartitionBoundsAsync(range.From, ArchiveTransferPlanner.RequiredBounds(range.From, range.To)[^1], ct)
                    .ConfigureAwait(false);
                archivedKeys = await archived.ArchivedPeriodKeysAsync(range.From, range.To, ct).ConfigureAwait(false);
            }

            facts.Add(new ArchiveTransferYearFacts(group.Key, full, bounds, archivedKeys, restoring.GetValueOrDefault(group.Key)));
        }

        return ArchiveTransferPlanner.Plan(enabled, facts);
    }

    private static ArchiveTransferProjectFacts Facts(
        Project project, ProjectWindow window, DateTime utcNow, IReadOnlyList<ArchiveBlocker> blockers)
        => new(
            project.Id, project.Code, project.Status, project.IsArchiving, project.PeriodKind,
            utcNow >= window.EndsAtUtc, blockers);
}

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a): попередній перегляд плану перенесення для адміністратора — які роки й проєкти
/// переїдуть наступної ночі і що заважає решті. Право — <c>Project.Manage</c> (як у налаштувань архіву). Лише читання.
/// </summary>
/// <remarks>
/// Те саме показує журнал служби диригента щоночі (і за вимкненого перемикача — «було б перенесено»): перед оновленням
/// майданчика людина вимикає перенесення (рядок <c>0</c>), розгортає, дивиться план і лише тоді вмикає.
/// </remarks>
public sealed class ArchiveTransferPreviewHandler(
    ArchiveTransferPlanning planning,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право.</summary>
    public const string Permission = ProjectArchiveSettingsHandlers.Permission;

    /// <summary>План на зараз — проєкти, яких користувач не бачить, лише лічильником (S-1).</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<ArchiveTransferPreviewView> GetAsync(CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var plan = await planning.PlanAsync(clock.UtcNow, ct).ConfigureAwait(false);
        return ArchiveTransferPreviewView.Of(plan, projectId => ProjectVisibility.IsVisible(profile, projectId));
    }
}

/// <summary>✎ archive-tails: рік, який нічне перенесення забрало б, і його проєкти.</summary>
/// <param name="Year">Рік.</param>
/// <param name="Projects">Усі проєкти року (партиція спільна — переїжджають разом).</param>
public sealed record ArchiveTransferPreviewYear(int Year, IReadOnlyList<ArchiveTransferProjectRef> Projects);

/// <summary>✎ restore-tails: рік, який нічне перенесення НЕ забере, з причиною для людини.</summary>
/// <param name="Year">Рік.</param>
/// <param name="Projects">Усі проєкти року.</param>
/// <param name="ReasonKey">
/// Ключ тексту причини (каталог рядків): <see cref="ArchiveTransferPreviewView.RestorePendingReasonKey"/> — «очікує повернення з
/// архіву».
/// </param>
public sealed record ArchiveTransferPreviewBlockedYear(int Year, IReadOnlyList<ArchiveTransferProjectRef> Projects, string ReasonKey);

/// <summary>
/// ✎ archive-tails: відповідь <c>GET /api/v1/settings/project-archive/transfer-preview</c> — що найближча ніч перенесе в
/// архів (<see cref="ArchiveTransferPlan.WouldTransfer"/>: незалежно від перемикача, щоб адміністратор бачив план ДО ввімкнення).
/// </summary>
/// <param name="TransferEnabled">Чинний перемикач нічного перенесення; <c>false</c> — список «було б перенесено».</param>
/// <param name="Years">Роки-кандидати за зростанням; порожньо — цієї ночі нічого не переїде.</param>
/// <param name="Blocked">
/// ✎ restore-tails: роки, які цієї ночі не переїдуть через чекаюче повернення з архіву (диригент їх пропускає), за зростанням.
/// Інші причини (неготовність тощо) тут не перелічуються — вони в журналі служби.
/// </param>
public sealed record ArchiveTransferPreviewView(
    bool TransferEnabled, IReadOnlyList<ArchiveTransferPreviewYear> Years, IReadOnlyList<ArchiveTransferPreviewBlockedYear> Blocked)
{
    /// <summary>✎ restore-tails: ключ причини «очікує повернення з архіву».</summary>
    public const string RestorePendingReasonKey = "projects.archiveTransferPreview.restorePending";

    /// <summary>Вид із плану.</summary>
    /// <param name="plan">План планувальника.</param>
    /// <param name="visible">
    /// ⛔ S-1 (аудит 17.12): чи бачить користувач проєкт; невидимі не називаються — один рядок <c>+N</c> (ідентифікатор 0) у
    /// кінці переліку року. <c>null</c> — без фільтра (журнал служби).
    /// </param>
    public static ArchiveTransferPreviewView Of(ArchiveTransferPlan plan, Func<int, bool>? visible = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(
            plan.Enabled,
            [.. plan.WouldTransfer.Select(y => new ArchiveTransferPreviewYear(y.Year, Redact(y.Projects, visible)))],
            [
                .. plan.Years
                    .Where(y => y.Issues.Any(i => i.Kind == ArchiveTransferBlocker.RestorePending))
                    .Select(y => new ArchiveTransferPreviewBlockedYear(y.Year, Redact(y.Projects, visible), RestorePendingReasonKey)),
            ]);
    }

    private static IReadOnlyList<ArchiveTransferProjectRef> Redact(
        IReadOnlyList<ArchiveTransferProjectRef> projects, Func<int, bool>? visible)
    {
        if (visible is null)
        {
            return projects;
        }

        var shown = projects.Where(p => visible(p.ProjectId)).ToList();
        var hidden = projects.Count - shown.Count;
        if (hidden > 0)
        {
            shown.Add(new ArchiveTransferProjectRef(0, ProjectWindowSettingsHandlers.HiddenCode(hidden)));
        }

        return shown;
    }
}
