// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/StreamFreeze.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ project-window (план 12.12, етап 4c, §7.4): місяці потоку, заморожені ПРОЄКТОМ-власником, — доповнення до погоджених.
/// «Заморожено» = погоджені ∪ місяці, чий власник поза вікном проєкту ∪ місяці архівного чи такого, що архівується,
/// проєкту. Синхронізація в замороженому місяці нічого не пише й не видаляє: розбіжність лише фіксується.
/// </summary>
/// <remarks>
/// ⛔ Жодної зміни поведінки в день викочування: проєкт заморожує місяці, лише коли має
/// <see cref="CalcSubjectProjectLink.Enforced"/> (<c>doc.Project.StreamEnforcement = 1</c>). Без таких прив'язок усі три
/// множини порожні, і «заморожено» дорівнює «погоджено», як доти.
/// <para>
/// Місяці рахуються з дат проєкту (<see cref="StreamOwner.OwnerOf"/>): власник місяця — єдина прив'язка, у дати якої
/// потрапляє перший день місяця, тож множини скінченні (місяці самих проєктів) і не залежать від збережених рядків.
/// </para>
/// </remarks>
/// <param name="WindowClosed">Місяці, чий власник поза вікном проєкту (вікно закрите, проєкт не архівний).</param>
/// <param name="Archived">Місяці архівного чи такого, що архівується, власника: не звіряються взагалі (рішення 14-D).</param>
/// <param name="Enforced">Усі місяці власників під новими правилами (зокрема відкриті).</param>
public sealed record StreamFreeze(IReadOnlySet<int> WindowClosed, IReadOnlySet<int> Archived, IReadOnlySet<int> Enforced)
{
    /// <summary>Причина розбіжності: рядок змінився чи з'явився в джерелі після закриття вікна проєкту.</summary>
    public const string ChangedAfterWindowReason = "row changed in source after the project window closed";

    /// <summary>Причина розбіжності: подія зникла з джерела після закриття вікна проєкту.</summary>
    public const string MissingAfterWindowReason = "event removed in source after the project window closed";

    /// <summary>Нічого не заморожено проєктами (старі правила).</summary>
    public static StreamFreeze None { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>());

    /// <summary>Чи заморожує місяць проєкт-власник (вікно закрите або архів).</summary>
    /// <param name="periodKey">Місяць (YYYYMM).</param>
    public bool ByProject(int periodKey) => WindowClosed.Contains(periodKey) || Archived.Contains(periodKey);

    /// <summary>Множина «заморожено»: погоджені й заморожені проєктом.</summary>
    /// <param name="approved">Погоджені місяці потоку.</param>
    public IReadOnlySet<int> With(IReadOnlySet<int> approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        if (WindowClosed.Count == 0 && Archived.Count == 0)
        {
            return approved;
        }

        var frozen = new HashSet<int>(approved);
        frozen.UnionWith(WindowClosed);
        frozen.UnionWith(Archived);
        return frozen;
    }

    /// <summary>
    /// Розбіжність замороженого місяця. Архівний місяць — <c>null</c>: рядки не чіпаються й розбіжність не фіксується.
    /// Погоджений — як доти (B69), під новими правилами ще й запис розбіжності потоку. Вікно закрите — лише запис
    /// розбіжності потоку (<see cref="CalcSubjectIssue.SourceChangedAfterWindowKind"/>).
    /// </summary>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="periodKey">Місяць рядка.</param>
    /// <param name="missing">Подія зникла з джерела (інакше — рядок змінився чи з'явився).</param>
    /// <param name="approved">Місяць погоджено.</param>
    public CalcSubjectSyncConflict? Classify(string rowKey, int periodKey, bool missing, bool approved)
    {
        if (Archived.Contains(periodKey))
        {
            return null;
        }

        if (approved || !WindowClosed.Contains(periodKey))
        {
            return new CalcSubjectSyncConflict(
                rowKey, periodKey, missing ? SyncPlan.MissingAfterApprovalReason : SyncPlan.ChangedAfterApprovalReason)
            {
                StreamIssueKind = Enforced.Contains(periodKey) ? CalcSubjectIssue.SourceChangedAfterApprovalKind : null,
            };
        }

        return new CalcSubjectSyncConflict(rowKey, periodKey, missing ? MissingAfterWindowReason : ChangedAfterWindowReason)
        {
            StreamIssueKind = CalcSubjectIssue.SourceChangedAfterWindowKind,
        };
    }

    /// <summary>
    /// Прив'язки, які синхронізація читає й звіряє: без архівних проєктів під новими правилами (рішення 14-D — їхній
    /// інтервал не читається й не звіряється).
    /// </summary>
    /// <param name="links">Прив'язки потоку.</param>
    public static IReadOnlyList<CalcSubjectProjectLink> Readable(IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        return links.Any(l => l.Enforced && l.Archived) ? [.. links.Where(l => !(l.Enforced && l.Archived))] : links;
    }

    /// <summary>
    /// Єдине визначення «вікно проєкту закрите»: кінець вікна прив'язки (<see cref="CalcSubjectProjectLink.WindowEndsAtUtc"/>,
    /// виключно) настав. Його читають і множина <see cref="WindowClosed"/> (синхронізація), і заборона запуску розрахунку
    /// та зміни запису «рік → проєкт-джерело» (<see cref="ClosedOwner"/>).
    /// </summary>
    /// <param name="link">Прив'язка потоку.</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    public static bool WindowElapsed(CalcSubjectProjectLink link, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(link);
        return link.WindowEndsAtUtc is { } end && utcNow >= end;
    }

    /// <summary>
    /// ✎ project-window (рішення власника 14.12 «закрите вікно блокує все однаково»): проєкт-власник місяця під новими
    /// правилами, чиє вікно закрите; <c>null</c> — місяць не заблоковано (власника немає, він під старими правилами або
    /// його вікно відкрите).
    /// </summary>
    /// <remarks>
    /// ⛔ На відміну від <see cref="WindowClosed"/>, архівний власник із закритим вікном тут теж блокує: архівування проєкту
    /// не повинно знову відкривати запуск місяця, який закрите вікно вже зупинило. Архівний власник, чиє вікно ще відкрите,
    /// цим правилом не блокується (як доти).
    /// </remarks>
    /// <param name="periodKey">Місяць (YYYYMM).</param>
    /// <param name="links">Усі прив'язки суб'єкта (власник місяця рахується серед усіх).</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    public static CalcSubjectProjectLink? ClosedOwner(int periodKey, IReadOnlyList<CalcSubjectProjectLink> links, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (StreamOwner.OwnerOf(periodKey, links) is not { } ownerId)
        {
            return null;
        }

        var owner = links.First(l => l.ProjectId == ownerId);
        return owner.Enforced && WindowElapsed(owner, utcNow) ? owner : null;
    }

    /// <summary>Місяці, заморожені проєктами потоку на момент <paramref name="utcNow"/>.</summary>
    /// <param name="links">Усі прив'язки потоку (власник місяця рахується серед усіх).</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    public static StreamFreeze Of(IReadOnlyList<CalcSubjectProjectLink> links, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (!links.Any(l => l.Enforced))
        {
            return None;
        }

        var closed = new HashSet<int>();
        var archived = new HashSet<int>();
        var enforced = new HashSet<int>();
        foreach (var link in links.Where(l => l.Enforced))
        {
            for (var month = new DateOnly(link.PeriodStart.Year, link.PeriodStart.Month, 1); month <= link.PeriodEnd; month = month.AddMonths(1))
            {
                var key = (month.Year * 100) + month.Month;
                if (StreamOwner.OwnerOf(key, links) != link.ProjectId)
                {
                    continue;
                }

                enforced.Add(key);
                if (link.Archived)
                {
                    archived.Add(key);
                }
                else if (WindowElapsed(link, utcNow))
                {
                    closed.Add(key);
                }
            }
        }

        return new StreamFreeze(closed, archived, enforced);
    }
}
