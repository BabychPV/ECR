// src/Ecr.Domain/Services/CellWindowRule.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Services;

/// <summary>
/// Межі вікна згортки PI для комірки в UTC — ОДНЕ правило для календарного місяця (<c>D-462</c>, <c>D-463</c>)
/// і для власного вікна прив'язки комірки (<c>D-603</c>).
/// </summary>
/// <remarks>
/// ⛔ <see cref="Period.FoldBounds"/> делегує сюди з <c>spec = null</c>; гілку календарного місяця тут
/// не можна міняти, не змінивши поведінку матеріалізації й «Звідки це значення» для всіх наявних мапінгів.
/// </remarks>
public static class CellWindowRule
{
    /// <summary>Найдовший пошук дійсного місцевого часу в проміжку переходу на літній час.</summary>
    private static readonly TimeSpan MaxGap = TimeSpan.FromHours(4);

    /// <summary>
    /// Вікно комірки в періоді. Без <paramref name="spec"/> (або календарний місяць) — як до <c>D-603</c>:
    /// звичайна колонка — увесь період; колонка місяця — цей місяць усередині періоду; місяць поза
    /// періодом — <c>null</c>. Власне вікно — межі <paramref name="spec"/> від місяця колонки, межами
    /// періоду НЕ обрізається (<c>D-603</c>, відповідь 8).
    /// </summary>
    /// <param name="periodStart">Перший день періоду.</param>
    /// <param name="periodEnd">Останній день періоду, включно.</param>
    /// <param name="month">Місяць колонки; <c>null</c> — звичайна колонка.</param>
    /// <param name="spec">Вікно прив'язки; <c>null</c> — календарний місяць.</param>
    /// <param name="timeZone">Пояс майданчика (проєкту).</param>
    /// <returns>Напіввідкритий інтервал у UTC або <c>null</c>, якщо місяць не належить періоду.</returns>
    /// <remarks>
    /// Власне вікно: місцевий час, якого немає (перехід на літній час), зсувається вперед до першого
    /// дійсного — тобто на мить переходу; неоднозначний час (перехід назад) — за .NET, як зимовий
    /// (стандартний) час.
    /// </remarks>
    public static Period.UtcRange? Resolve(
        DateOnly periodStart, DateOnly periodEnd, int? month, CellWindowSpec? spec, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        if (month is not { } m || m is < 1 or > 12)
        {
            return Period.UtcBounds(periodStart, periodEnd, timeZone);
        }

        var first = new DateOnly(periodStart.Year, m, 1);
        var last = first.AddMonths(1).AddDays(-1);
        var from = first > periodStart ? first : periodStart;
        var to = last < periodEnd ? last : periodEnd;

        if (from > to)
        {
            return null;
        }

        if (spec is null || spec.Kind == CellWindowKind.CalendarMonth)
        {
            return Period.UtcBounds(from, to, timeZone);
        }

        var (localFrom, localTo) = spec.LocalBounds(first.Year, m);
        return new Period.UtcRange(ToUtc(localFrom, timeZone), ToUtc(localTo, timeZone));
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo timeZone)
    {
        var candidate = local;
        while (timeZone.IsInvalidTime(candidate) && candidate - local < MaxGap)
        {
            candidate = candidate.AddMinutes(1);
        }

        return TimeZoneInfo.ConvertTimeToUtc(candidate, timeZone);
    }
}
