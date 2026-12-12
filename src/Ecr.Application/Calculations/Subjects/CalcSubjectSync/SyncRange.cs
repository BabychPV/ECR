// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncRange.cs
using System.Globalization;
using System.Text;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>Інтервал часу UTC [від; до).</summary>
/// <param name="FromUtc">Початок (включно).</param>
/// <param name="ToUtc">Кінець (виключно).</param>
public sealed record SyncInterval(DateTime FromUtc, DateTime ToUtc)
{
    /// <summary>Чи містить момент.</summary>
    /// <param name="utc">Момент UTC.</param>
    public bool Contains(DateTime utc) => utc >= FromUtc && utc < ToUtc;
}

/// <summary>
/// ✎ людина 10.12 (ПОСТІЙНО): діапазон синку потоку — ОБʼЄДНАННЯ періодів привʼязаних проєктів, кожен
/// <c>[PeriodStart − OffsetBefore; PeriodEnd + 1 д + YearGraceOffsetDays + OffsetAfter)</c> у поясі проєкту → UTC.
/// </summary>
/// <remarks>
/// Рахується з проєктів на КОЖНОМУ синку: новий звʼязок чи зміна періоду проєкту змінює діапазон без ручних правок.
/// Пільговий строк проєкту (<c>YearGraceOffsetDays</c>) — дні ПІСЛЯ кінця періоду (пізні правки попереднього року), як він
/// і означає в нічному перерахунку; зміщення звʼязку — понад нього.
/// </remarks>
public static class SyncRange
{
    /// <summary>Інтервал одного проєкту.</summary>
    /// <param name="link">Звʼязок.</param>
    /// <exception cref="ArgumentException">Невідомий пояс проєкту.</exception>
    public static SyncInterval Of(CalcSubjectProjectLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        var zone = Zone(link.TimeZoneId);
        var fromLocal = link.PeriodStart.AddDays(-link.OffsetBeforeDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var toLocal = link.PeriodEnd
            .AddDays(1 + Math.Max(0, link.YearGraceOffsetDays) + link.OffsetAfterDays)
            .ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new SyncInterval(TimeZoneInfo.ConvertTimeToUtc(fromLocal, zone), TimeZoneInfo.ConvertTimeToUtc(toLocal, zone));
    }

    /// <summary>Обʼєднання інтервалів усіх проєктів: перекриті й суміжні зливаються, за зростанням.</summary>
    /// <param name="links">Звʼязки.</param>
    public static IReadOnlyList<SyncInterval> Union(IEnumerable<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        var merged = new List<SyncInterval>();
        foreach (var interval in links.Select(Of).OrderBy(i => i.FromUtc))
        {
            if (merged.Count > 0 && interval.FromUtc <= merged[^1].ToUtc)
            {
                var last = merged[^1];
                merged[^1] = last with { ToUtc = interval.ToUtc > last.ToUtc ? interval.ToUtc : last.ToUtc };
            }
            else
            {
                merged.Add(interval);
            }
        }

        return merged;
    }

    /// <summary>
    /// ✎ PERF-3 (аудит calc-perf): інтервал, розрізаний на календарні місяці UTC: шматки не перетинаються, ідуть за зростанням
    /// і разом дають рівно <paramref name="interval"/> (перший і останній — неповні місяці, якщо межі не на першому числі).
    /// ✎ integ-pi-sync-chunked: з <paramref name="zone"/> — місяці місцевого часу поясу (межа — місцева північ першого числа,
    /// у UTC): місяць шматка збігається з місяцем періоду події в проєкті.
    /// </summary>
    /// <param name="interval">Інтервал.</param>
    /// <param name="zone">Пояс місяців; <c>null</c> — UTC.</param>
    public static IEnumerable<SyncInterval> Months(SyncInterval interval, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(interval);
        var from = interval.FromUtc;
        while (from < interval.ToUtc)
        {
            var next = NextMonthStartUtc(from, zone ?? TimeZoneInfo.Utc);
            var to = next < interval.ToUtc ? next : interval.ToUtc;
            yield return new SyncInterval(from, to);
            from = to;
        }
    }

    /// <summary>Початок наступного місяця місцевого часу поясу (UTC), строго після <paramref name="fromUtc"/>.</summary>
    /// <param name="fromUtc">Момент UTC.</param>
    /// <param name="zone">Пояс.</param>
    public static DateTime NextMonthStartUtc(DateTime fromUtc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), zone);
        var first = new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
        while (zone.IsInvalidTime(first))
        {
            // Північ, якої немає (перехід на літній час опівночі), — перша наявна година.
            first = first.AddHours(1);
        }

        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(first, zone), DateTimeKind.Utc);
    }

    /// <summary>Підпис діапазону: <c>від..до;</c> на інтервал (ISO, UTC). Інший підпис — водяний знак скидається.</summary>
    /// <param name="intervals">Інтервали.</param>
    public static string Signature(IEnumerable<SyncInterval> intervals)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        var text = new StringBuilder();
        foreach (var i in intervals)
        {
            text.Append(i.FromUtc.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)).Append("..")
                .Append(i.ToUtc.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)).Append(';');
        }

        return text.ToString();
    }

    /// <summary>Пояс за ідентифікатором (Windows або IANA).</summary>
    /// <param name="timeZoneId">Ідентифікатор.</param>
    public static TimeZoneInfo Zone(string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException ex)
        {
            throw new ArgumentException($"Пояс проєкту «{timeZoneId}» невідомий.", nameof(timeZoneId), ex);
        }
    }
}
