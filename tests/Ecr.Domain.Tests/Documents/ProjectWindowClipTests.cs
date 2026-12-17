using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Documents;

/// <summary>
/// ✎ F-1 (рішення власника 17.12, «шаблон не може бути ширшим за проєкт»): ефективна межа місяця —
/// <c>min(момент політики, кінець вікна проєкту)</c>. Довша політика (LAND_OPEN, закриття +900 днів) обрізається кінцем
/// вікна; коротша — без змін; рівність — кінець вікна; кінець вікна — опівніч у поясі проєкту.
/// </summary>
/// <remarks>
/// Мутаційні докази: (1) у <c>PeriodStateCalculator.Calculate</c> брати <c>period.ComputedCloseAt</c> без
/// <c>Clip</c> → <see cref="Довга_політика_закривається_кінцем_вікна"/> червоний (Grace замість Closed);
/// (2) <c>YearGraceWindow.Clip</c> повертає <c>EndsAtUtc</c> завжди → <see cref="Коротка_політика_без_змін"/> червоний.
/// </remarks>
public sealed class ProjectWindowClipTests
{
    private static readonly PeriodStateCalculator Calculator = new();

    /// <summary>UTC+5 без переходу на літній час.</summary>
    private static readonly TimeZoneInfo Site = TimeZoneInfo.CreateCustomTimeZone(
        "SITE+5", TimeSpan.FromHours(5), "Майданчик UTC+5", "Майданчик UTC+5");

    private static readonly DateOnly ProjectEnd = new(2026, 12, 31);

    private static DateTime SiteTime(int year, int month, int day, int hour = 0, int minute = 0)
        => TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified), Site);

    private static Period Month(int month, int graceOffsetDays, int hardCloseOffsetDays)
    {
        var period = new Period(
            projectId: 1, new PeriodKey((2026 * 100) + month), sequence: (byte)month,
            new DateOnly(2026, month, 1), new DateOnly(2026, month, DateTime.DaysInMonth(2026, month)));

        period.RecomputeBoundaries(
            new PeriodPolicy(EcrCode.Create("P"), openOffsetDays: 0, graceOffsetDays: graceOffsetDays,
                             hardCloseOffsetDays: hardCloseOffsetDays, yearGraceOffsetDays: 0),
            Site);

        return period;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-1")]
    public void Довга_політика_закривається_кінцем_вікна()
    {
        var march = Month(3, graceOffsetDays: 900, hardCloseOffsetDays: 900); // LAND_OPEN-подібна
        var window = YearGraceWindow.For(ProjectEnd, 0, Site);

        // Контроль: без вікна місяць відкритий роками.
        Assert.Equal(PeriodState.Open, Calculator.Calculate(march, SiteTime(2027, 1, 1), Site));

        Assert.Equal(PeriodState.Open, Calculator.Calculate(march, SiteTime(2026, 12, 31, 23, 59), Site, window));
        Assert.Equal(PeriodState.Closed, Calculator.Calculate(march, SiteTime(2027, 1, 1), Site, window));
        Assert.Equal(PeriodState.Closed, Calculator.Effective(march, SiteTime(2027, 1, 1), window));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-1")]
    public void Довга_політика_відкрита_до_кінця_вікна()
    {
        var march = Month(3, graceOffsetDays: 900, hardCloseOffsetDays: 900);
        var window = YearGraceWindow.For(ProjectEnd, 45, Site);

        // Строк подання й закриття обидва обрізано кінцем вікна: до нього місяць відкритий, як за політикою.
        Assert.Equal(PeriodState.Open, Calculator.Calculate(march, SiteTime(2027, 2, 14, 23, 59), Site, window));
        Assert.Equal(PeriodState.Closed, Calculator.Calculate(march, SiteTime(2027, 2, 15), Site, window));

        // Автоповернення вимкнене — вікно місяців не тримає, але закриває їх своїм кінцем так само.
        var noHold = window with { HoldsYear = false };
        Assert.Equal(PeriodState.Closed, Calculator.Calculate(march, SiteTime(2027, 2, 15), Site, noHold));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-1")]
    public void Коротка_політика_без_змін()
    {
        var march = Month(3, graceOffsetDays: 15, hardCloseOffsetDays: 30);
        var window = YearGraceWindow.For(ProjectEnd, 45, Site);

        Assert.Equal(march.ComputedCloseAt, window.Clip(march.ComputedCloseAt));
        Assert.Equal(march.ComputedGraceAt, window.Clip(march.ComputedGraceAt));
        Assert.Equal(PeriodState.Open, Calculator.Calculate(march, SiteTime(2026, 4, 14, 23, 59), Site, window));
        Assert.Equal(PeriodState.Grace, Calculator.Calculate(march, SiteTime(2026, 4, 15), Site, window));
        Assert.Equal(PeriodState.Closed, Calculator.Calculate(march, SiteTime(2026, 5, 1), Site, window));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-1")]
    public void Рівність_межа_кінець_вікна_опівніч_у_поясі_проєкту()
    {
        var window = YearGraceWindow.For(ProjectEnd, 0, Site);

        // Кінець вікна — опівніч 01.01.2027 за майданчиком UTC+5 = 31.12.2026 19:00 UTC.
        Assert.Equal(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc), window.EndsAtUtc);
        Assert.Equal(window.EndsAtUtc, window.Clip(window.EndsAtUtc));
        Assert.Equal(window.EndsAtUtc, window.Clip(window.EndsAtUtc.AddTicks(1)));
        Assert.Equal(window.EndsAtUtc.AddTicks(-1), window.Clip(window.EndsAtUtc.AddTicks(-1)));

        // Грудень із політикою, що закриває рівно опівночі 01.01 (+1 доба): та сама межа, що й вікно.
        var december = Month(12, graceOffsetDays: 1, hardCloseOffsetDays: 1);
        Assert.Equal(window.EndsAtUtc, december.ComputedCloseAt);
        Assert.Equal(PeriodState.Open, Calculator.Calculate(december, window.EndsAtUtc.AddTicks(-1), Site, window));
        Assert.Equal(PeriodState.Closed, Calculator.Calculate(december, window.EndsAtUtc, Site, window));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-1")]
    public void Ручне_відкриття_адміністратора_лишається()
    {
        var march = Month(3, graceOffsetDays: 900, hardCloseOffsetDays: 900);
        var window = YearGraceWindow.For(ProjectEnd, 45, Site);
        march.AdvanceTo(PeriodState.Closed, SiteTime(2027, 1, 20));
        march.Reopen(SiteTime(2027, 2, 10), "admin", SiteTime(2027, 1, 20), window.EndsAtUtc);

        // F-3: пізні правки адміністратора в межах вікна — Grace, як доти.
        Assert.Equal(PeriodState.Grace, Calculator.Calculate(march, SiteTime(2027, 2, 1), Site, window with { HoldsYear = false }));
    }
}
