// tests/Ecr.Domain.Tests/Services/TemplatePeriodRuleTests.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Xunit;

namespace Ecr.Domain.Tests.Services;

/// <summary>
/// ✎ project-window (етап 2, план §5.2 п. 2): правило шаблону в проєкті — види × стани проєкту × межі (31.12/01.01 у
/// UTC+5, високосний лютий, зміщення 0/45/180/400, квартальний і річний проєкти).
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): «усе вікно — всі дані» віддає стан проєкту — червоні <c>Усе_вікно_всі_дані_*</c>; без обрізання межами
/// вікна (<c>Min(…, window.EndsAtUtc)</c>) — червоний <c>Помісячне_обрізається_кінцем_вікна</c>; повторне відкриття для
/// «як у проєкті» — червоний <c>Як_у_проєкті_і_річні_дані_не_чіпають_стан_періоду</c>.
/// </remarks>
public sealed class TemplatePeriodRuleTests
{
    // Asia/Atyrau = UTC+05:00 без переходів: опівніч 01.01.2027 майданчика = 31.12.2026 19:00 UTC.
    private static readonly TimeZoneInfo Site = TimeZoneInfo.FindSystemTimeZoneById("Asia/Atyrau");

    private static readonly PeriodOffsets Policy = new(OpenOffsetDays: 0, GraceOffsetDays: 5, HardCloseOffsetDays: 15);

    public static TheoryData<ProjectTemplateRuleKind, PeriodState> PassThrough()
    {
        var data = new TheoryData<ProjectTemplateRuleKind, PeriodState>();
        foreach (var kind in new[] { ProjectTemplateRuleKind.Inherit, ProjectTemplateRuleKind.WholeWindowYearData })
        {
            foreach (var state in Enum.GetValues<PeriodState>())
            {
                data.Add(kind, state);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PassThrough))]
    public void Як_у_проєкті_і_річні_дані_не_чіпають_стан_періоду(ProjectTemplateRuleKind kind, PeriodState projectState)
    {
        Assert.False(TemplatePeriodRule.AffectsPeriodData(kind));

        // Навіть «відкрито до» в майбутньому не підіймає Closed: це робить стан проєкту, а не правило шаблону.
        var period = new TemplateRulePeriod(new(2026, 3, 1), new(2026, 3, 31), ReopenedUntil: Utc(2030, 1, 1));
        foreach (var now in new[] { Utc(2026, 1, 1), Utc(2026, 12, 31, 19), Utc(2027, 6, 1) })
        {
            Assert.Equal(
                projectState,
                TemplatePeriodRule.PeriodData(projectState, new TemplateRule(kind, Policy), period, Window(2026, 45), Site, now));
        }
    }

    [Theory]
    [InlineData(ProjectTemplateRuleKind.Inherit)]
    [InlineData(ProjectTemplateRuleKind.Monthly)]
    public void Річні_дані_за_вікном_лише_для_видів_усе_вікно(ProjectTemplateRuleKind kind)
        => Assert.Null(TemplatePeriodRule.YearLevelData(kind, Window(2026, 45), Utc(2027, 1, 10)));

    [Theory]
    [InlineData(ProjectTemplateRuleKind.WholeWindowYearData)]
    [InlineData(ProjectTemplateRuleKind.WholeWindowAll)]
    public void Річні_дані_рівно_як_YearEditWindowRule(ProjectTemplateRuleKind kind)
    {
        var window = Window(2026, 45);
        foreach (var now in new[]
                 {
                     Utc(2025, 3, 1), Utc(2026, 12, 31, 18, 59, 59), Utc(2026, 12, 31, 19), Utc(2027, 2, 14, 18, 59, 59),
                     Utc(2027, 2, 14, 19),
                 })
        {
            Assert.Equal(YearEditWindowRule.State(now, window), TemplatePeriodRule.YearLevelData(kind, window, now));
        }
    }

    [Theory]
    [InlineData(PeriodState.Scheduled)]
    [InlineData(PeriodState.Open)]
    [InlineData(PeriodState.Grace)]
    [InlineData(PeriodState.Closed)]
    public void Усе_вікно_всі_дані_відкрито_до_кінця_року_незалежно_від_стану_проєкту(PeriodState projectState)
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.WholeWindowAll);
        var march = new TemplateRulePeriod(new(2026, 3, 1), new(2026, 3, 31));

        // 31.12 23:59:59 майданчика = 18:59:59 UTC — ще Open; 01.01 00:00 майданчика — Grace.
        Assert.Equal(PeriodState.Open, TemplatePeriodRule.PeriodData(projectState, rule, march, Window(2026, 45), Site, Utc(2026, 12, 31, 18, 59, 59)));
        Assert.Equal(PeriodState.Grace, TemplatePeriodRule.PeriodData(projectState, rule, march, Window(2026, 45), Site, Utc(2026, 12, 31, 19)));
    }

    [Theory]
    [InlineData(0, 2026, 12, 31)]     // вікна немає: до 31.12 включно Open, з 01.01 одразу закрито
    [InlineData(45, 2027, 2, 14)]
    [InlineData(180, 2027, 6, 29)]
    [InlineData(400, 2028, 2, 4)]     // 2028 — високосний; через 29.02 не переходить
    public void Усе_вікно_всі_дані_закриваються_після_останнього_дня_зміщення(int offset, int y, int m, int d)
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.WholeWindowAll);
        var dec = new TemplateRulePeriod(new(2026, 12, 1), new(2026, 12, 31));
        var window = Window(2026, offset);
        Assert.Equal(new DateOnly(y, m, d), window.LastDay);

        // Опівніч дня після останнього (майданчика) = 19:00 UTC останнього дня.
        var closesAt = Utc(y, m, d, 19);
        Assert.Equal(
            offset == 0 ? PeriodState.Open : PeriodState.Grace,
            TemplatePeriodRule.PeriodData(PeriodState.Closed, rule, dec, window, Site, closesAt.AddSeconds(-1)));
        Assert.Equal(PeriodState.Closed, TemplatePeriodRule.PeriodData(PeriodState.Open, rule, dec, window, Site, closesAt));
    }

    [Theory]
    [InlineData(ProjectTemplateRuleKind.Monthly)]
    [InlineData(ProjectTemplateRuleKind.WholeWindowAll)]
    public void Повторне_відкриття_піднімає_Closed_до_Grace_до_строку(ProjectTemplateRuleKind kind)
    {
        var rule = new TemplateRule(kind, Policy);
        var until = Utc(2028, 6, 1);
        var march = new TemplateRulePeriod(new(2026, 3, 1), new(2026, 3, 31), ReopenedUntil: until);
        var window = Window(2026, 45);

        Assert.Equal(PeriodState.Grace, TemplatePeriodRule.PeriodData(PeriodState.Closed, rule, march, window, Site, until.AddSeconds(-1)));
        Assert.Equal(PeriodState.Closed, TemplatePeriodRule.PeriodData(PeriodState.Closed, rule, march, window, Site, until));
    }

    [Fact]
    public void Помісячне_у_високосному_лютому_рахує_межі_від_29_02()
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly, Policy);
        var feb = new TemplateRulePeriod(new(2028, 2, 1), new(2028, 2, 29));
        var window = Window(2028, 45);

        // Відкриття — опівніч 01.02 майданчика (31.01 19:00 UTC); пізня правка з 05.03 (29.02 + 5); закриття з 15.03.
        Assert.Equal(PeriodState.Scheduled, Monthly(PeriodState.Open, rule, feb, window, Utc(2028, 1, 31, 18, 59, 59)));
        Assert.Equal(PeriodState.Open, Monthly(PeriodState.Closed, rule, feb, window, Utc(2028, 1, 31, 19)));
        Assert.Equal(PeriodState.Open, Monthly(PeriodState.Closed, rule, feb, window, Utc(2028, 3, 4, 18, 59, 59)));
        Assert.Equal(PeriodState.Grace, Monthly(PeriodState.Open, rule, feb, window, Utc(2028, 3, 4, 19)));
        Assert.Equal(PeriodState.Grace, Monthly(PeriodState.Open, rule, feb, window, Utc(2028, 3, 14, 18, 59, 59)));
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Open, rule, feb, window, Utc(2028, 3, 14, 19)));
    }

    [Fact]
    public void Помісячне_у_вікні_року_тримає_місяці_року_в_Grace_далі_закрито()
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly, Policy);
        var march = new TemplateRulePeriod(new(2026, 3, 1), new(2026, 3, 31));
        var window = Window(2026, 45);

        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Open, rule, march, window, Utc(2026, 12, 31, 18, 59, 59)));
        Assert.Equal(PeriodState.Grace, Monthly(PeriodState.Closed, rule, march, window, Utc(2026, 12, 31, 19)));
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Grace, rule, march, window, Utc(2027, 2, 14, 19)));
    }

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 5): автоповернення вимкнено (перемикач системи чи шаблону) — у вікні року місяці
    /// не тримаються в Grace; поза вікном року — як було.
    /// </summary>
    [Fact]
    public void Помісячне_без_автоповернення_у_вікні_року_не_тримає_Grace()
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly, Policy) { YearEndHold = false };
        var march = new TemplateRulePeriod(new(2026, 3, 1), new(2026, 3, 31));
        var window = Window(2026, 45);

        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Closed, rule, march, window, Utc(2026, 12, 31, 19)));
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Closed, rule, march, window, Utc(2027, 1, 20)));
    }

    [Fact]
    public void Помісячне_обрізається_кінцем_вікна()
    {
        // Закриття грудня за політикою — 31.12 + 60 = 01.03.2029, а вікно (45) кінчається опівночі 15.02.2029.
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly, new PeriodOffsets(0, 5, 60));
        var dec = new TemplateRulePeriod(new(2028, 12, 1), new(2028, 12, 31));
        var window = Window(2028, 45);

        Assert.Equal(PeriodState.Open, Monthly(PeriodState.Closed, rule, dec, window, Utc(2029, 1, 4, 18, 59, 59)));
        Assert.Equal(PeriodState.Grace, Monthly(PeriodState.Open, rule, dec, window, Utc(2029, 2, 14, 18, 59, 59)));
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Open, rule, dec, window, Utc(2029, 2, 14, 19)));
    }

    [Fact]
    public void Помісячне_без_політики_як_у_проєкті()
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly);
        var march = new TemplateRulePeriod(new(2026, 3, 1), new(2026, 3, 31));
        foreach (var state in Enum.GetValues<PeriodState>())
        {
            Assert.Equal(state, Monthly(state, rule, march, Window(2026, 45), Utc(2026, 5, 1)));
        }
    }

    [Fact]
    public void Квартальний_проєкт_межі_від_кінця_кварталу()
    {
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly, new PeriodOffsets(0, 10, 20));
        var q1 = new TemplateRulePeriod(new(2026, 1, 1), new(2026, 3, 31));
        var window = Window(2026, 180);

        Assert.Equal(PeriodState.Scheduled, Monthly(PeriodState.Open, rule, q1, window, Utc(2025, 12, 31, 18, 59, 59)));
        Assert.Equal(PeriodState.Open, Monthly(PeriodState.Scheduled, rule, q1, window, Utc(2025, 12, 31, 19)));
        Assert.Equal(PeriodState.Grace, Monthly(PeriodState.Open, rule, q1, window, Utc(2026, 4, 9, 19)));
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Open, rule, q1, window, Utc(2026, 4, 19, 19)));
        Assert.Equal(
            PeriodState.Open,
            TemplatePeriodRule.PeriodData(PeriodState.Closed, new TemplateRule(ProjectTemplateRuleKind.WholeWindowAll), q1, window, Site, Utc(2026, 7, 1)));
    }

    [Fact]
    public void Річний_проєкт_межі_від_31_12_і_обрізання_вікном()
    {
        // Річний період 01.01–31.12.2026; пізня правка з 06.01.2027 (31.12 + 6), закриття 31.12 + 400 обрізане вікном 0.
        var rule = new TemplateRule(ProjectTemplateRuleKind.Monthly, new PeriodOffsets(0, 6, 400));
        var year = new TemplateRulePeriod(new(2026, 1, 1), new(2026, 12, 31));

        Assert.Equal(PeriodState.Open, Monthly(PeriodState.Closed, rule, year, Window(2026, 45), Utc(2026, 12, 31, 18, 59, 59)));
        Assert.Equal(PeriodState.Open, Monthly(PeriodState.Closed, rule, year, Window(2026, 45), Utc(2027, 1, 5, 18, 59, 59)));
        Assert.Equal(PeriodState.Grace, Monthly(PeriodState.Open, rule, year, Window(2026, 45), Utc(2027, 1, 5, 19)));
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Open, rule, year, Window(2026, 45), Utc(2027, 2, 14, 19)));

        // Вікно 0: кінець року = кінець вікна — з 01.01 закрито.
        Assert.Equal(PeriodState.Closed, Monthly(PeriodState.Open, rule, year, Window(2026, 0), Utc(2026, 12, 31, 19)));
    }

    private static PeriodState Monthly(
        PeriodState projectState, TemplateRule rule, TemplateRulePeriod period, YearGraceWindow window, DateTime now)
        => TemplatePeriodRule.PeriodData(projectState, rule, period, window, Site, now);

    private static YearGraceWindow Window(int year, int offset) => YearGraceWindow.For(new DateOnly(year, 12, 31), offset, Site);

    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0, int s = 0)
        => new(y, m, d, h, min, s, DateTimeKind.Utc);
}
