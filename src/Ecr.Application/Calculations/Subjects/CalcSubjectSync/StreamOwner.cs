// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/StreamOwner.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ project-window (план 12.12, етап 4, §7.2): власник місяця потоку — ЄДИНА прив'язка, у дати проєкту якої
/// (<c>PeriodStart…PeriodEnd</c> включно, без зміщень і хвостів) потрапляє перший день місяця. Обчислюється, не
/// зберігається: дати проєкту незмінні, а заборона перетину (<see cref="StreamBindingRule"/>) робить власника єдиним.
/// </summary>
/// <remarks>
/// SQL-відповідник — <c>calc.fn_StreamOwner(@CalcSubjectId, @PeriodKey)</c> (міграція <c>PW02StreamWindow</c>); тотожність
/// тримає тест <c>StreamOwnerSqlParityTests</c>. Місяць без прив'язки або з кількома (довідковий потік на двох проєктах,
/// старі дані з перетином) власника не має — <c>null</c>.
/// <para>
/// Місяць події — за МІСЦЕВИМ часом її ПОЧАТКУ (рішення людини §1.3): подія через північ 31.12 цілком належить року
/// початку. Місяць рядка синхронізація бере з <see cref="RowPeriodKey"/> (етап 4b): нове правило — лише під новими правилами потоків.
/// </para>
/// </remarks>
public static class StreamOwner
{
    /// <summary>Місяць (YYYYMM) події за місцевим часом її початку.</summary>
    /// <param name="eventStartUtc">Початок події, UTC.</param>
    /// <param name="timeZoneId">Пояс проєкту (IANA).</param>
    /// <returns>Ключ місяця.</returns>
    public static int PeriodKeyOf(DateTime eventStartUtc, string timeZoneId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(eventStartUtc, DateTimeKind.Utc), SyncRange.Zone(timeZoneId));
        return (local.Year * 100) + local.Month;
    }

    /// <summary>Проєкт-власник місяця; <c>null</c> — власника немає (жодна прив'язка або кілька).</summary>
    /// <param name="periodKey">Місяць (YYYYMM).</param>
    /// <param name="links">Прив'язки потоку.</param>
    /// <returns>Id проєкту або <c>null</c>.</returns>
    public static int? OwnerOf(int periodKey, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (FirstDay(periodKey) is not { } first)
        {
            return null;
        }

        int? owner = null;
        foreach (var link in links)
        {
            if (first < link.PeriodStart || first > link.PeriodEnd)
            {
                continue;
            }

            if (owner is not null)
            {
                return null;
            }

            owner = link.ProjectId;
        }

        return owner;
    }

    /// <summary>
    /// Проєкт-власник події: місяць початку рахується в поясі кожної прив'язки, власник — єдина прив'язка, що володіє
    /// цим місяцем.
    /// </summary>
    /// <param name="eventStartUtc">Початок події, UTC.</param>
    /// <param name="links">Прив'язки потоку.</param>
    /// <returns>Власник і місяць події в його поясі; <c>null</c> — власника немає.</returns>
    public static (int ProjectId, int PeriodKey)? OwnerOfEvent(DateTime eventStartUtc, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        (int ProjectId, int PeriodKey)? owner = null;
        foreach (var link in links)
        {
            var key = PeriodKeyOf(eventStartUtc, link.TimeZoneId);
            if (FirstDay(key) is not { } first || first < link.PeriodStart || first > link.PeriodEnd)
            {
                continue;
            }

            if (owner is not null)
            {
                return null;
            }

            owner = (link.ProjectId, key);
        }

        return owner;
    }

    /// <summary>
    /// ✎ project-window (етап 4b, §7.2): місяць РЯДКА потоку. Під новими правилами — місяць місцевого часу ПОЧАТКУ події
    /// (колонка діапазону): подія через північ 31.12 цілком у році початку, а колонка дати лишається лише датою «станом на».
    /// Під старими — як доти (<paramref name="legacyDay"/>: колонка дати, без неї — день події).
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки в день викочування: нове правило діє, лише коли проєкт-власник місяця початку має
    /// <see cref="CalcSubjectProjectLink.Enforced"/>; місяць без власника (поза проєктами або з кількома) — лише коли
    /// під новими правилами ВСІ прив'язки потоку. Місяці збігаються — рішення не потрібне.
    /// </remarks>
    /// <param name="localStart">Початок події в місцевому часі проєкту.</param>
    /// <param name="legacyDay">День рядка за старим правилом (колонка дати, інакше день події).</param>
    /// <param name="links">Прив'язки потоку.</param>
    /// <returns>Ключ місяця (YYYYMM).</returns>
    public static int RowPeriodKey(DateTime localStart, DateTime legacyDay, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        var byStart = (localStart.Year * 100) + localStart.Month;
        var legacy = (legacyDay.Year * 100) + legacyDay.Month;
        if (byStart == legacy)
        {
            return byStart;
        }

        var enforced = OwnerOf(byStart, links) is { } owner
            ? links.First(l => l.ProjectId == owner).Enforced
            : links.Count > 0 && links.All(l => l.Enforced);
        return enforced ? byStart : legacy;
    }

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5; рішення 11-A, 23-A): місяць «без проєкту» — рядки зберігаються, але не рахуються, не
    /// погоджуються і не йдуть у звіти. Це місяць, чий проєкт-власник під новими правилами ще чернетка, або місяць без
    /// власника (жодна прив'язка або кілька), коли під новими правилами ВСІ прив'язки потоку.
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки в день викочування: власник під старими правилами, або місяць без власника, коли хоч одна
    /// прив'язка під старими (чи прив'язок немає зовсім), — <c>false</c>, як доти. SQL-відповідник —
    /// <c>rpt.fn_CalcSubjectMonthScope</c> (<c>05-rpt-views.sql</c>); тотожність тримає тест <c>CalcSubjectRowViewTests</c>.
    /// Довідковий потік (без методології) цим правилом зі звітів не ховається — це рішає викликач.
    /// </remarks>
    /// <param name="periodKey">Місяць (YYYYMM).</param>
    /// <param name="links">Прив'язки потоку.</param>
    /// <returns><c>true</c> — місяць без проєкту під новими правилами.</returns>
    public static bool WithoutProject(int periodKey, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (OwnerOf(periodKey, links) is { } owner)
        {
            var link = links.First(l => l.ProjectId == owner);
            return link.Enforced && link.Draft;
        }

        return links.Count > 0 && links.All(l => l.Enforced);
    }

    /// <summary>
    /// ✎ sync-months-outside-project (AC-1): the month overlaps the dates (<c>PeriodStart…PeriodEnd</c>, without
    /// offsets) of NO linked project. A stream linked to no project at all has no «outside»: it is queued and calculated as before
    /// (such streams exist on purpose, e.g. a shadow stream for the parity check). The sync reads a margin around the project dates and stores those rows, but a month outside
    /// every project is never queued, under any stream rules: the run has no source project of that year (ECR-CALC-4091) and the
    /// margin holds only part of the month.
    /// </summary>
    /// <param name="periodKey">Month (YYYYMM).</param>
    /// <param name="links">Stream links.</param>
    /// <returns><c>true</c> — there are links and none of the projects covers any day of the month (or the key is not a month).</returns>
    public static bool OutsideProjects(int periodKey, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (links.Count == 0)
        {
            return false;
        }

        if (FirstDay(periodKey) is not { } first)
        {
            return true;
        }

        var last = first.AddMonths(1).AddDays(-1);
        return !links.Any(l => first <= l.PeriodEnd && l.PeriodStart <= last);
    }

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5 «поява власника»): місяць має власника під новими правилами, який рахується, —
    /// активний проєкт (не чернетка, не архів) з відкритим вікном.
    /// </summary>
    /// <param name="periodKey">Місяць (YYYYMM).</param>
    /// <param name="links">Прив'язки потоку.</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    /// <returns><c>true</c> — власник є, під новими правилами, вікно відкрите.</returns>
    public static bool OwnedAndOpen(int periodKey, IReadOnlyList<CalcSubjectProjectLink> links, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (OwnerOf(periodKey, links) is not { } owner)
        {
            return false;
        }

        var link = links.First(l => l.ProjectId == owner);
        return link.Enforced && !link.Draft && !link.Archived && !(link.WindowEndsAtUtc is { } end && utcNow >= end);
    }

    /// <summary>Перший день місяця; <c>null</c> — ключ не є місяцем.</summary>
    private static DateOnly? FirstDay(int periodKey)
    {
        var year = periodKey / 100;
        var month = periodKey % 100;
        return year is >= 1 and <= 9999 && month is >= 1 and <= 12 ? new DateOnly(year, month, 1) : null;
    }
}

/// <summary>
/// ✎ project-window (план 12.12, етап 4, §7.3; рішення 12-A): «один потік — один об'єкт». Прив'язки потоку не можуть
/// мати проєктів із перетином дат (ЛИШЕ дати <c>PeriodStart…PeriodEnd</c>, без зміщень і хвостів — діапазони читання
/// сусідніх років перетинаються завжди) і мусять бути в одному часовому поясі.
/// </summary>
/// <remarks>
/// ⛔ Жодної зміни поведінки в день викочування: пара проєктів перевіряється, лише коли ХОЧА Б ОДИН із них має
/// <c>doc.Project.StreamEnforcement = 1</c>. Довідковий потік (без методології) не перевіряється взагалі — це рішає
/// викликач.
/// </remarks>
public static class StreamBindingRule
{
    /// <summary>Перше порушення серед проєктів прив'язок; <c>null</c> — порушень немає.</summary>
    /// <param name="projects">Проєкти прив'язок потоку (після запису).</param>
    /// <returns>Порушення.</returns>
    public static StreamBindingViolation? FirstViolation(IReadOnlyList<StreamBindingProject> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var ordered = projects.OrderBy(p => p.ProjectId).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                var (a, b) = (ordered[i], ordered[j]);
                if (!a.Enforced && !b.Enforced)
                {
                    continue;
                }

                if (Between(a, b) is { } kind)
                {
                    return new StreamBindingViolation(kind, a, b);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Порушення між двома проєктами одного потоку БЕЗ огляду на <see cref="StreamBindingProject.Enforced"/>: перетин дат,
    /// інакше — різні пояси; <c>null</c> — пара чиста. Те саме правило, що у звіті перед-перевірки
    /// (<c>tools/calc-streams/precheck-stream-enforcement.sql</c>) і в перегляді перед увімкненням правил на проєкті.
    /// </summary>
    /// <param name="a">Перший проєкт.</param>
    /// <param name="b">Другий проєкт.</param>
    /// <returns>Вид порушення або <c>null</c>.</returns>
    public static StreamBindingViolationKind? Between(StreamBindingProject a, StreamBindingProject b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.PeriodStart <= b.PeriodEnd && b.PeriodStart <= a.PeriodEnd)
        {
            return StreamBindingViolationKind.DatesOverlap;
        }

        return string.Equals(a.TimeZoneId, b.TimeZoneId, StringComparison.OrdinalIgnoreCase)
            ? null
            : StreamBindingViolationKind.TimeZonesDiffer;
    }
}

/// <summary>Вид порушення правила прив'язок потоку.</summary>
public enum StreamBindingViolationKind
{
    /// <summary>Дати проєктів перетинаються.</summary>
    DatesOverlap = 1,

    /// <summary>Проєкти в різних часових поясах.</summary>
    TimeZonesDiffer = 2,
}

/// <summary>Порушення правила прив'язок потоку.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="First">Перший проєкт пари (менший Id).</param>
/// <param name="Second">Другий проєкт пари.</param>
public sealed record StreamBindingViolation(StreamBindingViolationKind Kind, StreamBindingProject First, StreamBindingProject Second);
