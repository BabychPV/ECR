// src/Ecr.Domain/ValueObjects/CellWindowSpec.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Domain.ValueObjects;

/// <summary>Вид вікна комірки місячної колонки (<c>D-603</c>).</summary>
public enum CellWindowKind : byte
{
    /// <summary>Календарний місяць колонки в межах періоду — як <c>Period.FoldBounds</c> до <c>D-603</c>.</summary>
    CalendarMonth = 0,

    /// <summary>Власне вікно: межі задано зсувом місяця, днем і годиною; межами періоду не обрізається.</summary>
    Custom = 1,
}

/// <summary>
/// Вікно комірки місячної колонки, прив'язаної до PI (<c>D-603</c>): з якого проміжку згортати точки
/// і який проміжок показувати в «Звідки це значення».
/// </summary>
/// <remarks>
/// Межа = (зсув місяця від місяця колонки, день, година) у поясі проєкту; початок включно, кінець
/// ВИКЛЮЧНО. Приклад «з 26-го попереднього місяця по 25-те включно»: початок (−1, 26, 0), кінець (0, 26, 0).
/// День <c>0</c> — останній день місяця; день, якого в місяці немає (31 квітня), — теж останній день.
/// ✎ D-603 (N днів до кінця місяця): від'ємний день −k — за k днів до останнього (останній день мінус k), k ≤
/// <see cref="MaxDaysBeforeLast"/>; межа «за N днів до кінця місяця» (опівночі) = день <c>−(N − 1)</c>, N = 1…28.
/// ⛔ Перевірка — для КОЖНОГО місяця року (звичайного й високосного): вікно, порожнє лише в лютому,
/// відмовляється одразу, а не на синку в лютому.
/// </remarks>
public sealed record CellWindowSpec
{
    /// <summary>Найдовше вікно, діб (<c>D-603</c>, відповідь 7).</summary>
    public const int MaxLengthDays = 366;

    /// <summary>Найбільший зсув місяця межі від місяця колонки, за модулем.</summary>
    public const int MaxMonthOffset = 12;

    /// <summary>
    /// Найбільше k у дні −k («останній день мінус k»): 27 — у лютому звичайного року це ще 1-ше число, тож межа є в
    /// кожному місяці.
    /// </summary>
    public const int MaxDaysBeforeLast = 27;

    /// <summary>Найменший день межі (<c>−MaxDaysBeforeLast</c>).</summary>
    public const int MinDay = -MaxDaysBeforeLast;

    /// <summary>Найбільший день межі.</summary>
    public const int MaxDay = 31;

    /// <summary>Календарний місяць колонки — поведінка до <c>D-603</c>.</summary>
    public static CellWindowSpec CalendarMonth { get; } = new(CellWindowKind.CalendarMonth, 0, 1, 0, 1, 1, 0);

    private CellWindowSpec(
        CellWindowKind kind,
        int startMonthOffset, int startDay, int startHour,
        int endMonthOffset, int endDay, int endHour)
    {
        Kind = kind;
        StartMonthOffset = startMonthOffset;
        StartDay = startDay;
        StartHour = startHour;
        EndMonthOffset = endMonthOffset;
        EndDay = endDay;
        EndHour = endHour;
    }

    /// <summary>Вид вікна.</summary>
    public CellWindowKind Kind { get; }

    /// <summary>Зсув місяця початку від місяця колонки (−12…12).</summary>
    public int StartMonthOffset { get; }

    /// <summary>День початку (1…31; 0 — останній день місяця; −k — за k днів до останнього, k ≤ 27).</summary>
    public int StartDay { get; }

    /// <summary>Година початку (0…23) у поясі проєкту.</summary>
    public int StartHour { get; }

    /// <summary>Зсув місяця кінця від місяця колонки (−12…12).</summary>
    public int EndMonthOffset { get; }

    /// <summary>День кінця, виключно (1…31; 0 — останній день місяця; −k — за k днів до останнього, k ≤ 27).</summary>
    public int EndDay { get; }

    /// <summary>Година кінця, виключно (0…23) у поясі проєкту.</summary>
    public int EndHour { get; }

    /// <summary>Створює власне вікно або кидає доменний виняток.</summary>
    /// <param name="startMonthOffset">Зсув місяця початку.</param>
    /// <param name="startDay">День початку (0 — останній день місяця, −k — за k днів до останнього).</param>
    /// <param name="startHour">Година початку.</param>
    /// <param name="endMonthOffset">Зсув місяця кінця.</param>
    /// <param name="endDay">День кінця, виключно (0 — останній день місяця, −k — за k днів до останнього).</param>
    /// <param name="endHour">Година кінця, виключно.</param>
    /// <returns>Перевірене вікно.</returns>
    /// <exception cref="DomainException">
    /// <c>ECR-INT-0422</c> — частина межі поза діапазоном, або хоч для одного місяця року вікно порожнє
    /// чи довше <see cref="MaxLengthDays"/> діб.
    /// </exception>
    public static CellWindowSpec Custom(
        int startMonthOffset, int startDay, int startHour,
        int endMonthOffset, int endDay, int endHour)
    {
        RequireRange(startMonthOffset, -MaxMonthOffset, MaxMonthOffset, "startMonthOffset");
        RequireDay(startDay, "startDay");
        RequireRange(startHour, 0, 23, "startHour");
        RequireRange(endMonthOffset, -MaxMonthOffset, MaxMonthOffset, "endMonthOffset");
        RequireDay(endDay, "endDay");
        RequireRange(endHour, 0, 23, "endHour");

        var spec = new CellWindowSpec(
            CellWindowKind.Custom, startMonthOffset, startDay, startHour, endMonthOffset, endDay, endHour);

        // Звичайний і високосний рік: лютий 28 і 29 діб, решта місяців однакові.
        foreach (var year in (ReadOnlySpan<int>)[2025, 2024])
        {
            for (var month = 1; month <= 12; month++)
            {
                var (from, to) = spec.LocalBounds(year, month);
                var length = to - from;
                if (length <= TimeSpan.Zero || length > TimeSpan.FromDays(MaxLengthDays))
                {
                    throw new DomainException(
                        ErrorCodes.SourceUnitChanged,
                        $"Вікно комірки для місяця {month:00}.{year} має бути довше нуля й не довше {MaxLengthDays} діб "
                        + $"(вийшло {from:yyyy-MM-dd HH:mm} — {to:yyyy-MM-dd HH:mm}).",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-INT-0422.cellWindow.lengthOutOfRange",
                            ["month"] = month,
                            ["year"] = year,
                            ["from"] = from.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                            ["to"] = to.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                            ["maxDays"] = MaxLengthDays,
                        });
                }
            }
        }

        return spec;
    }

    /// <summary>Межі вікна місяця колонки в місцевому часі (без поясу), кінець виключно.</summary>
    /// <param name="year">Рік місяця колонки.</param>
    /// <param name="month">Місяць колонки (1…12).</param>
    /// <returns>Початок і кінець у місцевому часі.</returns>
    public (DateTime From, DateTime To) LocalBounds(int year, int month)
    {
        var anchor = new DateOnly(year, month, 1);
        return (Point(anchor, StartMonthOffset, StartDay, StartHour), Point(anchor, EndMonthOffset, EndDay, EndHour));
    }

    private static DateTime Point(DateOnly anchor, int monthOffset, int day, int hour)
    {
        var first = anchor.AddMonths(monthOffset);
        var daysInMonth = DateTime.DaysInMonth(first.Year, first.Month);
        var actualDay = day <= 0 ? daysInMonth + day : Math.Min(day, daysInMonth);
        return new DateTime(first.Year, first.Month, actualDay, hour, 0, 0, DateTimeKind.Unspecified);
    }

    /// <summary>
    /// ✎ integ-pi-binding-next AC-4 (tester b89): a boundary day below <see cref="MinDay"/> is "N days before month end" with N
    /// above <c>MaxDaysBeforeLast + 1</c>; the refusal names N and the 1…28 range, not the technical day "-44".
    /// </summary>
    private static void RequireDay(int value, string field)
    {
        if (value < MinDay)
        {
            throw new DomainException(
                ErrorCodes.SourceUnitChanged,
                $"Cell window boundary '{field}': {1 - value} days before month end, allowed 1…{MaxDaysBeforeLast + 1}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.cellWindow.daysBeforeEndOutOfRange",
                    ["field"] = field,
                    ["days"] = 1 - value,
                    ["max"] = MaxDaysBeforeLast + 1,
                });
        }

        RequireRange(value, MinDay, MaxDay, field);
    }

    private static void RequireRange(int value, int min, int max, string field)
    {
        if (value < min || value > max)
        {
            throw new DomainException(
                ErrorCodes.SourceUnitChanged,
                $"Межа вікна комірки: «{field}» = {value}, дозволено {min}…{max}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.cellWindow.partOutOfRange",
                    ["field"] = field,
                    ["value"] = value,
                    ["min"] = min,
                    ["max"] = max,
                });
        }
    }
}
