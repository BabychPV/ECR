// tests/Ecr.Domain.Tests/Services/CellWindowRuleTests.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Services;

/// <summary>
/// Вікно комірки (<c>D-603</c>): календарний місяць = <see cref="Period.FoldBounds"/> до <c>D-603</c>,
/// власне вікно — зсув, перехід року, останній день, літній час, межі довжини.
/// </summary>
public sealed class CellWindowRuleTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    /// <summary>Фіксований +05:00 без літнього часу — еталони записано явно.</summary>
    private static readonly TimeZoneInfo Atyrau = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();

    private static readonly TimeZoneInfo Kyiv = SiteTimeZone.Create("Europe/Kyiv").ToTimeZoneInfo();

    /// <summary>«З 26-го попереднього місяця по 25-те включно».</summary>
    private static readonly CellWindowSpec Shifted26 = CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0);

    private static DateTime U(int y, int mo, int d, int h = 0) => new(y, mo, d, h, 0, 0, DateTimeKind.Utc);

    /// <summary>Копія <c>Period.FoldBounds</c> ДО <c>D-603</c> — еталон незмінності.</summary>
    private static Period.UtcRange? OldFoldBounds(DateOnly periodStart, DateOnly periodEnd, int? monthNumber, TimeZoneInfo zone)
    {
        if (monthNumber is not { } month || month is < 1 or > 12)
        {
            return Period.UtcBounds(periodStart, periodEnd, zone);
        }

        var first = new DateOnly(periodStart.Year, month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        var from = first > periodStart ? first : periodStart;
        var to = last < periodEnd ? last : periodEnd;

        return from > to ? null : Period.UtcBounds(from, to, zone);
    }

    public static TheoryData<string, string, string> Periods() => new()
    {
        { "UTC", "2026-01-01", "2026-12-31" },
        { "UTC", "2024-01-01", "2024-12-31" },          // високосний лютий
        { "Asia/Atyrau", "2026-01-01", "2026-12-31" },
        { "Europe/Kyiv", "2026-01-01", "2026-12-31" },
        { "Europe/Kyiv", "2026-03-01", "2026-03-31" },  // місячний період
        { "America/New_York", "2024-02-10", "2024-11-20" }, // неповний рік
        { "Asia/Atyrau", "2026-07-01", "2026-09-30" },  // квартал
    };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    [MemberData(nameof(Periods))]
    public void Календарний_місяць_дає_те_саме_що_FoldBounds_до_D603(string zoneId, string start, string end)
    {
        var zone = SiteTimeZone.Create(zoneId).ToTimeZoneInfo();
        var ps = DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture);
        var pe = DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture);

        foreach (int? month in new int?[] { null, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 })
        {
            var expected = OldFoldBounds(ps, pe, month, zone);
            Assert.Equal(expected, Period.FoldBounds(ps, pe, month, zone));
            Assert.Equal(expected, CellWindowRule.Resolve(ps, pe, month, null, zone));
            Assert.Equal(expected, CellWindowRule.Resolve(ps, pe, month, CellWindowSpec.CalendarMonth, zone));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void FoldBounds_регресія_явні_значення()
    {
        var y26s = new DateOnly(2026, 1, 1);
        var y26e = new DateOnly(2026, 12, 31);

        // Річний період, Атирау (+05:00).
        Assert.Equal(new Period.UtcRange(U(2025, 12, 31, 19), U(2026, 12, 31, 19)), Period.FoldBounds(y26s, y26e, null, Atyrau));
        Assert.Equal(new Period.UtcRange(U(2025, 12, 31, 19), U(2026, 12, 31, 19)), Period.FoldBounds(y26s, y26e, 0, Atyrau));
        Assert.Equal(new Period.UtcRange(U(2025, 12, 31, 19), U(2026, 12, 31, 19)), Period.FoldBounds(y26s, y26e, 13, Atyrau));
        Assert.Equal(new Period.UtcRange(U(2025, 12, 31, 19), U(2026, 1, 31, 19)), Period.FoldBounds(y26s, y26e, 1, Atyrau));
        Assert.Equal(new Period.UtcRange(U(2026, 1, 31, 19), U(2026, 2, 28, 19)), Period.FoldBounds(y26s, y26e, 2, Atyrau));
        Assert.Equal(new Period.UtcRange(U(2026, 11, 30, 19), U(2026, 12, 31, 19)), Period.FoldBounds(y26s, y26e, 12, Atyrau));

        // Місячний період: свій місяць — місяць; чужий — null.
        var mar = new DateOnly(2026, 3, 1);
        var marEnd = new DateOnly(2026, 3, 31);
        Assert.Equal(new Period.UtcRange(U(2026, 2, 28, 19), U(2026, 3, 31, 19)), Period.FoldBounds(mar, marEnd, 3, Atyrau));
        Assert.Null(Period.FoldBounds(mar, marEnd, 4, Atyrau));

        // Неповний високосний рік: лютий обрізано початком періоду.
        Assert.Equal(
            new Period.UtcRange(U(2024, 2, 9, 19), U(2024, 2, 29, 19)),
            Period.FoldBounds(new DateOnly(2024, 2, 10), new DateOnly(2024, 12, 31), 2, Atyrau));

        // UTC, високосний лютий.
        Assert.Equal(
            new Period.UtcRange(U(2024, 2, 1), U(2024, 3, 1)),
            Period.FoldBounds(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 2, Utc));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void Власне_вікно_календарного_місяця_збігається_з_календарним_у_повному_році()
    {
        var calendarAsCustom = CellWindowSpec.Custom(0, 1, 0, 1, 1, 0);
        foreach (var year in new[] { 2024, 2026 })
        {
            var ps = new DateOnly(year, 1, 1);
            var pe = new DateOnly(year, 12, 31);
            for (var m = 1; m <= 12; m++)
            {
                Assert.Equal(
                    Period.FoldBounds(ps, pe, m, Kyiv),
                    CellWindowRule.Resolve(ps, pe, m, calendarAsCustom, Kyiv));
            }
        }
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    [InlineData(1, 2025, 12, 26, 2026, 1, 26)]   // січень — з грудня попереднього року
    [InlineData(2, 2026, 1, 26, 2026, 2, 26)]
    [InlineData(3, 2026, 2, 26, 2026, 3, 26)]
    [InlineData(12, 2026, 11, 26, 2026, 12, 26)] // грудень — у межах року
    public void Зсунуте_вікно_26_попереднього_по_25_включно(int month, int fy, int fm, int fd, int ty, int tm, int td)
    {
        var range = CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), month, Shifted26, Utc);

        Assert.Equal(new Period.UtcRange(U(fy, fm, fd), U(ty, tm, td)), range);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void Зсунуте_вікно_в_поясі_проєкту_і_не_обрізане_періодом()
    {
        // Атирау +05:00: опівніч 26.12.2025 місцевого = 25.12.2025 19:00 UTC.
        Assert.Equal(
            new Period.UtcRange(U(2025, 12, 25, 19), U(2026, 1, 25, 19)),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 1, Shifted26, Atyrau));

        // Місячний період січня: вікно виходить у попередній рік (D-603, відповідь 8).
        Assert.Equal(
            new Period.UtcRange(U(2025, 12, 26), U(2026, 1, 26)),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), 1, Shifted26, Utc));

        // Місяць поза періодом — не комірка цього періоду, як і в календарного.
        Assert.Null(CellWindowRule.Resolve(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), 4, Shifted26, Utc));

        // Звичайна колонка — увесь період незалежно від вікна.
        Assert.Equal(
            Period.UtcBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), Utc),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), null, Shifted26, Utc));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void День_0_останній_день_місяця_і_неіснуючий_день_теж_останній()
    {
        // Від останнього дня місяця до останнього дня наступного.
        var lastToLast = CellWindowSpec.Custom(0, 0, 0, 1, 0, 0);
        Assert.Equal(
            new Period.UtcRange(U(2024, 2, 29), U(2024, 3, 31)),
            CellWindowRule.Resolve(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 2, lastToLast, Utc));
        Assert.Equal(
            new Period.UtcRange(U(2026, 2, 28), U(2026, 3, 31)),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 2, lastToLast, Utc));

        // 31-ше у квітні — 30-те.
        var day31 = CellWindowSpec.Custom(0, 31, 0, 1, 31, 0);
        Assert.Equal(
            new Period.UtcRange(U(2026, 4, 30), U(2026, 5, 31)),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 4, day31, Utc));
    }

    /// <summary>Пресет «N днів до кінця місяця»: обидві межі — опівночі за N днів до кінця свого місяця.</summary>
    private static CellWindowSpec DaysBeforeEnd(int startN, int endN) => CellWindowSpec.Custom(-1, -(startN - 1), 0, 0, -(endN - 1), 0);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void N_днів_до_кінця_місяця_N1_те_саме_що_день_0()
    {
        Assert.Equal(CellWindowSpec.Custom(-1, 0, 0, 0, 0, 0), DaysBeforeEnd(1, 1));

        // Березень 2026: з 28.02 (останній день лютого) до 31.03 (виключно).
        Assert.Equal(
            new Period.UtcRange(U(2026, 2, 28), U(2026, 3, 31)),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 3, DaysBeforeEnd(1, 1), Utc));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    // N = 3: межа — день (кількість днів місяця − 2).
    [InlineData(3, 2026, 2, "2026-01-29", "2026-02-26")]   // лютий звичайного року: 28 − 2
    [InlineData(3, 2028, 2, "2028-01-29", "2028-02-27")]   // лютий високосного: 29 − 2
    [InlineData(3, 2028, 3, "2028-02-27", "2028-03-29")]   // початок — у високосному лютому
    [InlineData(3, 2026, 4, "2026-03-29", "2026-04-28")]   // 30-денний місяць
    [InlineData(3, 2026, 5, "2026-04-28", "2026-05-29")]   // 31-денний місяць
    [InlineData(3, 2026, 1, "2025-12-29", "2026-01-29")]   // початок — у грудні попереднього року
    // N = 28: межа — день (кількість днів місяця − 27); у лютому звичайного року — 1-ше.
    [InlineData(28, 2026, 2, "2026-01-04", "2026-02-01")]
    [InlineData(28, 2028, 2, "2028-01-04", "2028-02-02")]
    [InlineData(28, 2026, 3, "2026-02-01", "2026-03-04")]
    [InlineData(28, 2026, 5, "2026-04-03", "2026-05-04")]
    [InlineData(28, 2027, 1, "2026-12-04", "2027-01-04")]
    public void N_днів_до_кінця_місяця_межі(int n, int year, int month, string from, string to)
    {
        var spec = DaysBeforeEnd(n, n);
        var f = DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture);
        var t = DateOnly.Parse(to, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(
            new Period.UtcRange(U(f.Year, f.Month, f.Day), U(t.Year, t.Month, t.Day)),
            CellWindowRule.Resolve(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), month, spec, Utc));

        // Межа «за N днів до кінця»: від межі до 1-го числа наступного місяця рівно N діб.
        Assert.Equal(n, new DateOnly(t.Year, t.Month, 1).AddMonths(1).DayNumber - t.DayNumber);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void N_днів_до_кінця_окремо_для_початку_й_кінця()
    {
        // Початок — 1-ше число місяця колонки, кінець — за 5 днів до кінця (день −4); Asia/Atyrau +05:00.
        var spec = CellWindowSpec.Custom(0, 1, 0, 0, -4, 0);
        Assert.Equal(
            new Period.UtcRange(new DateTime(2028, 1, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2028, 2, 24, 19, 0, 0, DateTimeKind.Utc)),
            CellWindowRule.Resolve(new DateOnly(2028, 1, 1), new DateOnly(2028, 12, 31), 2, spec, Atyrau));

        // Початок — за 2 дні до кінця попереднього місяця, кінець — календарний (1-ше наступного).
        var startOnly = CellWindowSpec.Custom(-1, -1, 0, 1, 1, 0);
        Assert.Equal(
            new Period.UtcRange(U(2026, 3, 30), U(2026, 5, 1)),
            CellWindowRule.Resolve(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 4, startOnly, Utc));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void Година_межі_в_поясі_з_літнім_часом()
    {
        var y = new DateOnly(2026, 1, 1);
        var ye = new DateOnly(2026, 12, 31);
        var sixAm = CellWindowSpec.Custom(0, 1, 6, 1, 1, 6);

        // Зима +02:00, літо +03:00.
        Assert.Equal(new Period.UtcRange(U(2026, 1, 1, 4), U(2026, 2, 1, 4)), CellWindowRule.Resolve(y, ye, 1, sixAm, Kyiv));
        Assert.Equal(new Period.UtcRange(U(2026, 7, 1, 3), U(2026, 8, 1, 3)), CellWindowRule.Resolve(y, ye, 7, sixAm, Kyiv));

        // 29.03.2026 03:00 місцевого не існує (03:00 → 04:00) — межа зсувається на мить переходу, 01:00 UTC.
        var springGap = CellWindowSpec.Custom(0, 29, 3, 1, 29, 3);
        Assert.Equal(new Period.UtcRange(U(2026, 3, 29, 1), U(2026, 4, 29, 0)), CellWindowRule.Resolve(y, ye, 3, springGap, Kyiv));

        // 25.10.2026 03:00 місцевого двічі (04:00 → 03:00) — береться зимовий час, 01:00 UTC.
        var autumnOverlap = CellWindowSpec.Custom(0, 25, 3, 1, 25, 3);
        Assert.Equal(new Period.UtcRange(U(2026, 10, 25, 1), U(2026, 11, 25, 1)), CellWindowRule.Resolve(y, ye, 10, autumnOverlap, Kyiv));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void Рівно_366_діб_дозволено()
    {
        // Високосний рік: 01.01.2024 → 01.01.2025 = 366 діб.
        var spec = CellWindowSpec.Custom(0, 1, 0, 12, 1, 0);

        Assert.Equal(
            new Period.UtcRange(U(2024, 1, 1), U(2025, 1, 1)),
            CellWindowRule.Resolve(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 1, spec, Utc));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    [InlineData(0, 26, 0, 0, 26, 0, "lengthOutOfRange")]   // порожнє
    [InlineData(0, 26, 0, -1, 26, 0, "lengthOutOfRange")]  // кінець раніше початку
    [InlineData(0, 30, 0, 0, 31, 0, "lengthOutOfRange")]   // порожнє лише в лютому й 30-денних місяцях
    [InlineData(0, 1, 0, 12, 1, 1, "lengthOutOfRange")]    // 366 діб + 1 година у високосному
    [InlineData(-12, 1, 0, 1, 1, 0, "lengthOutOfRange")]   // 13 місяців
    [InlineData(-13, 1, 0, 0, 1, 0, "partOutOfRange")]
    [InlineData(0, 32, 0, 1, 1, 0, "partOutOfRange")]
    [InlineData(0, 1, 24, 1, 1, 0, "partOutOfRange")]
    [InlineData(0, 1, 0, 1, -28, 0, "daysBeforeEndOutOfRange")]    // N = 29 днів до кінця місяця
    [InlineData(-1, -28, 0, 0, 0, 0, "daysBeforeEndOutOfRange")]
    [InlineData(-1, -44, 0, 0, 0, 0, "daysBeforeEndOutOfRange")]   // AC-4 (тестер b89): N = 45
    [InlineData(0, 27, 0, 0, -1, 0, "lengthOutOfRange")]   // 27-ме → передостаннє: порожнє лише в лютому звичайного року
    public void Недопустиме_вікно_відмовляється(int so, int sd, int sh, int eo, int ed, int eh, string reason)
    {
        var ex = Assert.Throws<DomainException>(() => CellWindowSpec.Custom(so, sd, sh, eo, ed, eh));

        Assert.Equal(ErrorCodes.SourceUnitChanged, ex.ErrorCode);
        Assert.Equal($"err.ECR-INT-0422.cellWindow.{reason}", ex.Details!["messageKey"]);
    }

    /// <summary>✎ integ-pi-binding-next AC-4: відмова «N днів» називає N і межу 1…28 (а не технічний день −44).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void N_днів_поза_межею_відмова_називає_N_і_межу()
    {
        var ex = Assert.Throws<DomainException>(() => CellWindowSpec.Custom(-1, -44, 0, 0, 0, 0));

        Assert.Equal("startDay", ex.Details!["field"]);
        Assert.Equal(45, ex.Details["days"]);
        Assert.Equal(28, ex.Details["max"]);
    }
}
