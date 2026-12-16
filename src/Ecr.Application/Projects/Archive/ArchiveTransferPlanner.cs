using Ecr.Domain.Enums;

namespace Ecr.Application.Projects.Archive;

/// <summary>Що заважає нічному перенесенню року в архів.</summary>
public enum ArchiveTransferBlocker
{
    /// <summary>Проєкт із періодами цього року не позначено заархівованим (активний, чернетка наступного року тощо).</summary>
    NotArchived = 1,

    /// <summary>Проєкт заархівовано, але рік не проходить правило ручної кнопки (§10.1): незакриті місяці, винятки, подані-непогоджені.</summary>
    NotReady = 2,

    /// <summary>Довільна гранулярність періодів: діапазон року наперед невідомий (<c>ArchiveRange</c>).</summary>
    CustomPeriods = 3,

    /// <summary>Прогін архівації/повернення цього проєкту ще триває (<c>IsArchiving</c>).</summary>
    Archiving = 4,

    /// <summary>Межі партицій <c>pf_ByPeriodKey</c> на діапазон року не створені (процедура відмовила б 50013/50017).</summary>
    PartitionBoundsMissing = 5,

    /// <summary>Частина діапазону вже в архіві, частина ні — потрібна людина (процедура відмовила б 50016).</summary>
    PartiallyTransferred = 6,

    /// <summary>
    /// ✎ restore-tails: на рік чекає запит повернення з архіву (<c>itg.ArchiveTransferRequest</c>, <c>Pending</c>) — тієї ж ночі
    /// диригент рік не переносить, а повертає (попередній перегляд показує «очікує повернення з архіву»).
    /// </summary>
    RestorePending = 7,
}

/// <summary>Факти одного проєкту з періодами року.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Status">Стан.</param>
/// <param name="IsArchiving">Триває прогін архівації/повернення.</param>
/// <param name="PeriodKind">Гранулярність.</param>
/// <param name="WindowClosed">Вікно проєкту закрите (кінець року + зміщення минув).</param>
/// <param name="ReadinessBlockers">
/// Причини за правилом ручної кнопки (<see cref="ArchiveMode.Manual"/>); оцінюються лише для заархівованих, інакше порожньо.
/// </param>
public sealed record ArchiveTransferProjectFacts(
    int ProjectId,
    string Code,
    ProjectStatus Status,
    bool IsArchiving,
    PeriodKind PeriodKind,
    bool WindowClosed,
    IReadOnlyList<ArchiveBlocker> ReadinessBlockers);

/// <summary>Факти року.</summary>
/// <param name="Year">Рік.</param>
/// <param name="Projects">Усі проєкти, що мають <c>doc.Period</c> цього року (партиція спільна).</param>
/// <param name="BoundKeys">Наявні межі <c>pf_ByPeriodKey</c> від початку року до місяця після кінця діапазону.</param>
/// <param name="ArchivedKeys">Періоди діапазону, що вже лежать в архіві (<c>IArchivedYearCheck</c>).</param>
/// <param name="RestorePendingProjectIds">
/// ✎ restore-tails: проєкти року з чекаючим запитом повернення з архіву; <c>null</c> чи порожньо — таких немає.
/// </param>
public sealed record ArchiveTransferYearFacts(
    int Year,
    IReadOnlyList<ArchiveTransferProjectFacts> Projects,
    IReadOnlyCollection<int> BoundKeys,
    IReadOnlyCollection<int> ArchivedKeys,
    IReadOnlyCollection<int>? RestorePendingProjectIds = null);

/// <summary>Причина, з якої рік не переноситься.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="ProjectId">Проєкт; <c>null</c> — причина року.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="Detail">Подробиці: стан проєкту, причини готовності, відсутні межі.</param>
public sealed record ArchiveTransferIssue(ArchiveTransferBlocker Kind, int? ProjectId, string? ProjectCode, string Detail);

/// <summary>Рішення щодо року.</summary>
/// <param name="Year">Рік.</param>
/// <param name="FromPeriodKey">Перший період діапазону (<c>null</c> — діапазон невідомий, Custom).</param>
/// <param name="ToPeriodKey">Останній період діапазону.</param>
/// <param name="AnchorProjectId">Проєкт, від імені якого кличеться процедура (найменший Id; журнал пише всіх).</param>
/// <param name="Projects">Проєкти року: Id і код.</param>
/// <param name="Issues">Що заважає; порожньо — рік кандидат.</param>
public sealed record ArchiveTransferYearPlan(
    int Year,
    int? FromPeriodKey,
    int? ToPeriodKey,
    int AnchorProjectId,
    IReadOnlyList<ArchiveTransferProjectRef> Projects,
    IReadOnlyList<ArchiveTransferIssue> Issues)
{
    /// <summary>Рік готовий до перенесення.</summary>
    public bool IsCandidate => Issues.Count == 0 && FromPeriodKey is not null && ToPeriodKey is not null;
}

/// <summary>Проєкт у плані.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Code">Код.</param>
public sealed record ArchiveTransferProjectRef(int ProjectId, string Code);

/// <summary>План нічного перенесення.</summary>
/// <param name="Enabled">Перемикач <see cref="ProjectArchiveSettings.TransferEnabledKey"/> (рядка немає — увімкнено).</param>
/// <param name="Years">Роки, що дійшли до розгляду (вікно закрите або натиснуто «Архівувати»), ще не перенесені.</param>
public sealed record ArchiveTransferPlan(bool Enabled, IReadOnlyList<ArchiveTransferYearPlan> Years)
{
    /// <summary>Що буде перенесено цієї ночі: кандидати, якщо перемикач увімкнено.</summary>
    public IReadOnlyList<ArchiveTransferYearPlan> Candidates => Enabled ? [.. Years.Where(y => y.IsCandidate)] : [];

    /// <summary>Те саме, що <see cref="Candidates"/>, але незалежно від перемикача — для попереднього перегляду.</summary>
    public IReadOnlyList<ArchiveTransferYearPlan> WouldTransfer => [.. Years.Where(y => y.IsCandidate)];
}

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a, §10.3): чистий планувальник нічного перенесення — які роки переносити.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Партиція <c>pf_ByPeriodKey</c> спільна для всіх проєктів року (<c>usp_ArchiveYear</c> переносить її цілком), тому рік —
/// кандидат лише тоді, коли КОЖЕН проєкт із періодами цього року заархівований, не в прогоні, не Custom і проходить правило
/// ручної кнопки (рішення власника 15.12, П4: не подані аркуші не блокують, відхилені можна зняти з очікування). Один
/// неготовий проєкт блокує рік усім — з причиною в плані.
/// </para>
/// <para>
/// Рік доходить до розгляду (П4), коли хоч один його проєкт має закрите вікно (кінець року + зміщення) або позначений
/// «Архівувати»; рік, де всі вікна ще відкриті й ніхто не натискав, у план не потрапляє (поточний рік — не шум у журналі).
/// Уже перенесений рік (усі періоди діапазону в архіві) — теж, крім року з чекаючим поверненням (✎ restore-tails).
/// </para>
/// <para>
/// ⛔ Межі партицій звіряються тим самим правилом, що ЗАПОБІЖНИКИ 2 і 2а процедури (межа на кожен період діапазону і
/// на місяць після нього): інакше процедура відмовила б 50013/50017 щоночі.
/// </para>
/// </remarks>
public static class ArchiveTransferPlanner
{
    /// <summary>Чи доходить рік до розгляду (П4): хоч одне вікно закрите або хоч один проєкт позначено заархівованим.</summary>
    /// <param name="projects">Проєкти року.</param>
    public static bool IsConsidered(IEnumerable<ArchiveTransferProjectFacts> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        return projects.Any(p => p.WindowClosed || p.Status == ProjectStatus.Archived);
    }

    /// <summary>Діапазон року за гранулярностями проєктів; <c>null</c> — є Custom або проєктів немає.</summary>
    /// <param name="year">Рік.</param>
    /// <param name="kinds">Гранулярності проєктів року.</param>
    /// <remarks>
    /// Найширший діапазон серед проєктів: квартальні ключі РРРР01..РРРР04 лежать у тих самих партиціях, що й місячні.
    /// </remarks>
    public static (int From, int To)? RangeOf(int year, IEnumerable<PeriodKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var list = kinds.ToList();
        if (list.Count == 0 || list.Contains(PeriodKind.Custom))
        {
            return null;
        }

        var periods = list.Max(k => k switch
        {
            PeriodKind.Monthly => 12,
            PeriodKind.Quarterly => 4,
            _ => 1,
        });
        return ((year * 100) + 1, (year * 100) + periods);
    }

    /// <summary>Межі, які мусять існувати для діапазону: кожен період і місяць після останнього.</summary>
    /// <param name="from">Перший період.</param>
    /// <param name="to">Останній період.</param>
    public static IReadOnlyList<int> RequiredBounds(int from, int to)
    {
        var keys = new List<int>();
        for (var key = from; key <= to; key++)
        {
            keys.Add(key);
        }

        keys.Add(to % 100 >= 12 ? ((to / 100) + 1) * 100 + 1 : to + 1);
        return keys;
    }

    /// <summary>План.</summary>
    /// <param name="enabled">Перемикач перенесення.</param>
    /// <param name="years">Факти років.</param>
    public static ArchiveTransferPlan Plan(bool enabled, IReadOnlyList<ArchiveTransferYearFacts> years)
    {
        ArgumentNullException.ThrowIfNull(years);
        var result = new List<ArchiveTransferYearPlan>();
        foreach (var year in years.OrderBy(y => y.Year))
        {
            if (year.Projects.Count == 0 || !IsConsidered(year.Projects))
            {
                continue;
            }

            var range = RangeOf(year.Year, year.Projects.Select(p => p.PeriodKind));
            var restoring = year.RestorePendingProjectIds ?? [];
            var fullyArchived = range is { } r && Enumerable.Range(r.From, r.To - r.From + 1).All(year.ArchivedKeys.Contains);
            if (fullyArchived && restoring.Count == 0)
            {
                // Уже перенесено (усі періоди діапазону в архіві) — не план, а історія. ✎ restore-tails: рік із чекаючим
                // поверненням лишається в плані — заблокований причиною «очікує повернення».
                continue;
            }

            var issues = new List<ArchiveTransferIssue>();
            foreach (var projectId in restoring.Distinct().Order())
            {
                // ⛔ Диригент тієї ж ночі рік повертає, а не переносить — рік не кандидат (і не «було б перенесено»).
                issues.Add(new ArchiveTransferIssue(
                    ArchiveTransferBlocker.RestorePending, projectId,
                    year.Projects.FirstOrDefault(p => p.ProjectId == projectId)?.Code, "restore requested"));
            }

            foreach (var project in year.Projects.OrderBy(p => p.ProjectId))
            {
                if (project.Status != ProjectStatus.Archived)
                {
                    issues.Add(new ArchiveTransferIssue(
                        ArchiveTransferBlocker.NotArchived, project.ProjectId, project.Code,
                        project.WindowClosed ? $"{project.Status}, window closed" : $"{project.Status}, window open"));
                }

                if (project.IsArchiving)
                {
                    issues.Add(new ArchiveTransferIssue(ArchiveTransferBlocker.Archiving, project.ProjectId, project.Code, "IsArchiving"));
                }

                if (project.PeriodKind == PeriodKind.Custom)
                {
                    issues.Add(new ArchiveTransferIssue(ArchiveTransferBlocker.CustomPeriods, project.ProjectId, project.Code, nameof(PeriodKind.Custom)));
                }

                if (project.Status == ProjectStatus.Archived && project.ReadinessBlockers.Count > 0)
                {
                    issues.Add(new ArchiveTransferIssue(
                        ArchiveTransferBlocker.NotReady, project.ProjectId, project.Code, string.Join(", ", project.ReadinessBlockers)));
                }
            }

            if (range is { } bounds)
            {
                var missing = RequiredBounds(bounds.From, bounds.To).Where(k => !year.BoundKeys.Contains(k)).ToList();
                if (missing.Count > 0)
                {
                    issues.Add(new ArchiveTransferIssue(
                        ArchiveTransferBlocker.PartitionBoundsMissing, null, null, string.Join(", ", missing)));
                }

                var archived = year.ArchivedKeys.Where(k => k >= bounds.From && k <= bounds.To).Order().ToList();
                if (archived.Count > 0 && !fullyArchived)
                {
                    issues.Add(new ArchiveTransferIssue(
                        ArchiveTransferBlocker.PartiallyTransferred, null, null, string.Join(", ", archived)));
                }
            }

            result.Add(new ArchiveTransferYearPlan(
                year.Year,
                range?.From,
                range?.To,
                year.Projects.Min(p => p.ProjectId),
                [.. year.Projects.OrderBy(p => p.ProjectId).Select(p => new ArchiveTransferProjectRef(p.ProjectId, p.Code))],
                issues));
        }

        return new ArchiveTransferPlan(enabled, result);
    }
}
