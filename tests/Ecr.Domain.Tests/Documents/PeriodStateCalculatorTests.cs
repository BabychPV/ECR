using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.Documents;

/// <summary>
/// Переходи станів періоду і, окремо, **пояс майданчика**: межі рахуються не
/// в UTC, інакше «останній день періоду» настає для користувача в інший час
/// (D-68).
/// </summary>
public sealed class PeriodStateCalculatorTests
{
    private static readonly PeriodStateCalculator Calculator = new();

    /// <summary>Актау: UTC+5 цілий рік, без переходу на літній час.</summary>
    private static readonly TimeZoneInfo Site = TimeZoneInfo.CreateCustomTimeZone(
        "SITE+5", TimeSpan.FromHours(5), "Майданчик UTC+5", "Майданчик UTC+5");

    /// <summary>Січень 2026: відкривається одразу, жорстко закривається 20-го лютого.</summary>
    private static Period January()
    {
        var period = new Period(
            projectId: 1, new PeriodKey(202601), sequence: 1,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));

        period.RecomputeBoundaries(
            new PeriodPolicy(EcrCode.Create("STD"), openOffsetDays: 0, graceOffsetDays: 5,
                             hardCloseOffsetDays: 20, yearGraceOffsetDays: 45),
            Site);

        return period;
    }

    private static DateTime SiteMidnight(int year, int month, int day)
        => TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified), Site);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void До_дати_відкриття_період_у_стані_Scheduled()
    {
        var state = Calculator.Calculate(January(), SiteMidnight(2025, 12, 20), Site);

        Assert.Equal(PeriodState.Scheduled, state);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Усередині_періоду_стан_Open()
    {
        var state = Calculator.Calculate(January(), SiteMidnight(2026, 1, 15), Site);

        Assert.Equal(PeriodState.Open, state);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.7")]
    public void Після_завершення_періоду_і_до_HardClose_стан_Grace()
    {
        // 31 січня минуло, 20 лютого ще ні.
        var state = Calculator.Calculate(January(), SiteMidnight(2026, 2, 10), Site);

        Assert.Equal(PeriodState.Grace, state);
    }

    /// <summary>
    /// ⛔ UI-аудит, lane 2 (Q-337): до фіксу `graceOffsetDays` у
    /// `RecomputeBoundaries` не читався ВЗАГАЛІ — період переходив з `Open`
    /// у `Grace` рівно наступного дня після кінця, хоч фікстура нижче
    /// налаштовує 5-денний пільговий строк. Мутаційний доказ: якщо хтось
    /// поверне `PeriodEnd.AddDays(1)` замість `PeriodEnd.AddDays(policy.
    /// GraceOffsetDays)`, момент "за день до завершення пільгового строку"
    /// (4 лютого) неправильно вже показав би `Grace` — цей тест впаде.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.7")]
    public void GraceOffsetDays_із_політики_реально_зсуває_перехід_Open_у_Grace()
    {
        var period = January(); // graceOffsetDays: 5, кінець періоду 31.01.

        // За день до спливання 5-денного пільгового строку — усе ще Open,
        // а не Grace: 5 днів ще не минуло.
        var beforeGraceElapses = SiteMidnight(2026, 2, 4);
        Assert.Equal(PeriodState.Open, Calculator.Calculate(period, beforeGraceElapses, Site));

        // Рівно на 5-й день (опівночі 5 лютого за майданчиком) — уже Grace.
        var graceStarts = SiteMidnight(2026, 2, 5);
        Assert.Equal(PeriodState.Grace, Calculator.Calculate(period, graceStarts, Site));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Після_HardClose_стан_Closed()
    {
        var state = Calculator.Calculate(January(), SiteMidnight(2026, 3, 1), Site);

        Assert.Equal(PeriodState.Closed, state);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.10")]
    public void Reopen_повертає_період_у_Grace_до_вказаного_моменту()
    {
        var period = January();
        var afterClose = SiteMidnight(2026, 3, 1);

        // Назад ходити не можна: період проходить увесь шлях, як його вела б
        // задача станів.
        period.TransitionTo(PeriodState.Open, SiteMidnight(2026, 1, 1));
        period.TransitionTo(PeriodState.Grace, SiteMidnight(2026, 2, 1));
        period.TransitionTo(PeriodState.Closed, afterClose);

        var until = SiteMidnight(2026, 3, 10);
        period.Reopen(until, "уточнення за листом №17", afterClose);

        // ⚠ Тимчасове відкриття ПЕРЕКРИВАЄ розрахунок за offsets: адміністратор
        // відкрив період свідомо і з причиною, і повертати його в Closed за
        // розкладом означало б скасувати рішення людини мовчки.
        Assert.Equal(PeriodState.Grace, Calculator.Calculate(period, SiteMidnight(2026, 3, 5), Site));

        // А після вказаного моменту розрахунок знову бере гору.
        Assert.Equal(PeriodState.Closed, Calculator.Calculate(period, SiteMidnight(2026, 3, 11), Site));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-0.6")]
    public void Межі_рахуються_у_поясі_майданчика_а_не_в_UTC()
    {
        var period = January();

        // Опівніч 1 січня в поясі UTC+5 — це 31 грудня 19:00 UTC.
        Assert.Equal(new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), period.ComputedOpenAt);

        // ⛔ UI-аудит, lane 2 (Q-337): до фіксу тут стояло жорстке
        // `PeriodEnd + 1` (2026-01-31 19:00 UTC, тобто опівніч 1 лютого) —
        // `graceOffsetDays: 5` цієї фікстури не впливав на результат
        // ВЗАГАЛІ. Правильно — `PeriodEnd + GraceOffsetDays` (31.01 + 5 =
        // 5 лютого, опівніч за майданчиком = 4 лютого 19:00 UTC), той
        // самий взірець, що й `ComputedCloseAt` рядком нижче.
        Assert.Equal(new DateTime(2026, 2, 4, 19, 0, 0, DateTimeKind.Utc), period.ComputedGraceAt);
        Assert.Equal(new DateTime(2026, 2, 19, 19, 0, 0, DateTimeKind.Utc), period.ComputedCloseAt);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Опівночі_за_поясом_майданчика_період_ще_відкритий_хоча_в_UTC_уже_наступна_доба()
    {
        var period = January();

        // 31 січня, 22:00 за майданчиком = 17:00 UTC того ж дня.
        // Але 31 січня 21:00 UTC — це вже 1 лютого 02:00 на майданчику.
        var lateOnLastDay = TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(2026, 1, 31, 22, 0, 0, DateTimeKind.Unspecified), Site);

        // ⚠ Ось заради чого весь пояс: якби межі рахувалися в UTC, період
        // закрився б для користувача о 19:00 його часу — за п'ять годин до
        // кінця останнього дня, рівно тоді, коли всі дозаповнюють форми.
        Assert.Equal(PeriodState.Open, Calculator.Calculate(period, lateOnLastDay, Site));
        Assert.True(lateOnLastDay.Day == 31);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Поточний_період_у_режимі_Auto_це_найраніший_Open()
    {
        var periods = new[]
        {
            Make(202601, PeriodState.Open),
            Make(202602, PeriodState.Open),
            Make(202512, PeriodState.Grace),
        };

        // Найраніший, а не найпізніший: якщо відкриті два періоди, робота йде
        // в тому, що мав закритися раніше — саме він горить.
        Assert.Equal(202601, Calculator.SelectCurrentPeriod(periods, Feb10, TimeZoneInfo.Utc)!.PeriodKeyValue);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Якщо_відкритих_немає_поточним_стає_найпізніший_Grace()
    {
        var periods = new[]
        {
            Make(202511, PeriodState.Grace),
            Make(202512, PeriodState.Grace),
            Make(202510, PeriodState.Closed),
        };

        Assert.Equal(202512, Calculator.SelectCurrentPeriod(periods, Feb10, TimeZoneInfo.Utc)!.PeriodKeyValue);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Якщо_немає_ні_Open_ні_Grace_поточного_періоду_немає()
    {
        var periods = new[] { Make(202510, PeriodState.Closed), Make(202603, PeriodState.Scheduled) };

        // null, а не «останній закритий»: підставити щось «розумне» означало б
        // показувати період, у якому працювати не можна, як поточний.
        Assert.Null(Calculator.SelectCurrentPeriod(periods, Feb10, TimeZoneInfo.Utc));
    }

    /// <summary>Момент для тестів вибору поточного періоду без обчислених меж (10.02.2026).</summary>
    private static readonly DateTime Feb10 = new(2026, 2, 10, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Місяць 2026 із межами за політикою і в стані <c>Open</c>.</summary>
    private static Period OpenMonth(int month, int graceOffsetDays, int hardCloseOffsetDays)
    {
        var start = new DateOnly(2026, month, 1);
        var period = new Period(
            projectId: 1, new PeriodKey(202600 + month), sequence: (byte)month,
            start, start.AddMonths(1).AddDays(-1));

        period.RecomputeBoundaries(
            new PeriodPolicy(EcrCode.Create("POL"), openOffsetDays: 0, graceOffsetDays: graceOffsetDays,
                             hardCloseOffsetDays: hardCloseOffsetDays, yearGraceOffsetDays: 0),
            Site);
        period.TransitionTo(PeriodState.Open, period.ComputedOpenAt);

        return period;
    }

    /// <summary>
    /// ⛔ F-12 (стенд 17.12): політика LAND_OPEN (Open ще 900 днів після кінця місяця) тримає відкритими всі 12 місяців
    /// року. «Найраніший Open» у грудні давав СІЧЕНЬ; січень не горить (його Open кінчається у 2028), тож поточний —
    /// календарний грудень.
    /// </summary>
    /// <remarks>Мутація: повернути «найраніший Open» — 202601 замість 202612, червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-12")]
    public void Довга_політика_у_грудні_поточним_робить_грудень_а_не_січень()
    {
        var periods = Enumerable.Range(1, 12).Select(m => OpenMonth(m, 900, 900)).ToArray();

        var chosen = Calculator.SelectCurrentPeriod(periods, SiteMidnight(2026, 12, 17), Site);

        Assert.Equal(202612, chosen!.PeriodKeyValue);
    }

    /// <summary>
    /// ⚠ F-12: навмисна поведінка для звичайної політики лишається — на початку грудня листопад ще Open до свого строку
    /// (30.11 + 5 = 5.12), він горить раніше за грудень і лишається поточним.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-12")]
    public void Звичайна_політика_на_початку_грудня_тримає_листопад_до_його_строку()
    {
        var periods = new[] { OpenMonth(11, 5, 20), OpenMonth(12, 5, 20) };

        Assert.Equal(202611, Calculator.SelectCurrentPeriod(periods, SiteMidnight(2026, 12, 3), Site)!.PeriodKeyValue);

        // Межа «горить» — у поясі майданчика: 4.12 23:00 за майданчиком листопад ще Open і поточний.
        var lateDec4 = TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(2026, 12, 4, 23, 0, 0, DateTimeKind.Unspecified), Site);
        Assert.Equal(202611, Calculator.SelectCurrentPeriod(periods, lateDec4, Site)!.PeriodKeyValue);
    }

    /// <summary>
    /// ⚠ F-12: рік проєкту скінчився, а місяці ще Open (LAND_OPEN) — поточний останній почалий (грудень), а не січень.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-12")]
    public void Після_кінця_року_з_довгою_політикою_поточний_останній_почалий_місяць()
    {
        var periods = Enumerable.Range(1, 12).Select(m => OpenMonth(m, 900, 900)).ToArray();

        Assert.Equal(202612, Calculator.SelectCurrentPeriod(periods, SiteMidnight(2027, 1, 10), Site)!.PeriodKeyValue);
    }

    private static Period Make(int key, PeriodState state)
    {
        var period = new Period(
            projectId: 1, new PeriodKey(key), sequence: (byte)(key % 100),
            new DateOnly(key / 100, key % 100, 1), new DateOnly(key / 100, key % 100, 28));

        var now = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        foreach (var step in Path(state))
        {
            period.TransitionTo(step, now);
        }

        return period;
    }

    /// <summary>Шлях переходів до потрібного стану: назад ходити не можна.</summary>
    private static IEnumerable<PeriodState> Path(PeriodState target)
        => target switch
        {
            PeriodState.Scheduled => [],
            PeriodState.Open => [PeriodState.Open],
            PeriodState.Grace => [PeriodState.Open, PeriodState.Grace],
            _ => [PeriodState.Open, PeriodState.Grace, PeriodState.Closed],
        };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-08")]
    public void Ефективний_стан_перевідкритого_періоду_після_until_Closed_без_задачі()
    {
        var period = January();
        period.AdvanceTo(PeriodState.Closed, SiteMidnight(2026, 2, 21));

        var until = SiteMidnight(2026, 3, 1);
        period.Reopen(until, "correction", SiteMidnight(2026, 2, 25));

        // Збережений стан — `Grace` доти, доки задача не прогнана.
        Assert.Equal(PeriodState.Grace, period.State);

        Assert.Equal(PeriodState.Grace, Calculator.Effective(period, until.AddSeconds(-1)));

        // ⛔ Мутація: `Effective` віддає `period.State` — тут `Grace`.
        Assert.Equal(PeriodState.Closed, Calculator.Effective(period, until.AddSeconds(18)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-08")]
    public void Ефективний_стан_не_відкриває_закритого_і_не_йде_назад()
    {
        // Закритий достроково: за датами ще `Open`, але назад — лише Reopen.
        var closed = January();
        closed.AdvanceTo(PeriodState.Closed, SiteMidnight(2026, 1, 10));
        Assert.Equal(PeriodState.Closed, Calculator.Effective(closed, SiteMidnight(2026, 1, 15)));

        // Збережений `Grace` раніше за дати — лишається `Grace`, не `Open`.
        var grace = January();
        grace.AdvanceTo(PeriodState.Grace, SiteMidnight(2026, 1, 10));
        Assert.Equal(PeriodState.Grace, Calculator.Effective(grace, SiteMidnight(2026, 1, 15)));

        // А відстала задача не заважає просунути вперед: `Scheduled` після
        // відкриття — вже `Open`.
        Assert.Equal(PeriodState.Open, Calculator.Effective(January(), SiteMidnight(2026, 1, 15)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-08")]
    public void Без_порахованих_меж_ефективний_стан_збережений()
    {
        // ⚠ Нульові межі дали б `Closed` будь-якому періоду.
        var period = new Period(
            projectId: 1, new PeriodKey(202601), sequence: 1,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        period.AdvanceTo(PeriodState.Open, SiteMidnight(2026, 1, 1));

        Assert.Equal(PeriodState.Open, Calculator.Effective(period, SiteMidnight(2026, 9, 1)));
    }

    /// <summary>Січень за політикою з іншими зсувами — «адміністратор змінив політику».</summary>
    private static void ChangePolicy(Period period, int openOffsetDays, int graceOffsetDays, int hardCloseOffsetDays)
        => period.RecomputeBoundaries(
            new PeriodPolicy(EcrCode.Create("NEW"), openOffsetDays, graceOffsetDays,
                             hardCloseOffsetDays, yearGraceOffsetDays: 45),
            Site);

    /// <summary>
    /// ⛔ Дефект: адміністратор подовжив пільговий строк, межі перераховано, і
    /// за новими межами період, що вже в <c>Grace</c>, «мав би» бути
    /// <c>Open</c>. План пропускав зворотний перехід лише з <c>Closed</c>, тож
    /// <c>Grace → Open</c> потрапляв у план, <c>Period.TransitionTo</c> кидав
    /// <c>ECR-PRD-0409</c>, і <c>PeriodStateJob</c> падав на цьому проєкті
    /// щогодини.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.10")]
    public void Подовжений_пільговий_строк_не_повертає_Grace_в_Open()
    {
        var period = January(); // пільга до 5 лютого
        period.AdvanceTo(PeriodState.Grace, SiteMidnight(2026, 2, 10));

        // Пільговий строк подовжено до 25 лютого: за датами 10 лютого — Open.
        ChangePolicy(period, openOffsetDays: 0, graceOffsetDays: 25, hardCloseOffsetDays: 40);
        var now = SiteMidnight(2026, 2, 12);
        Assert.Equal(PeriodState.Open, Calculator.Calculate(period, now, Site));

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: повернути в `Plan` перевірку «лише з Closed» →
        // тут план `Grace → Open`, і задача падала б на `TransitionTo`.
        Assert.Empty(Calculator.Plan([period], now, Site));

        var plan = Calculator.PlanTransitions([period], now, Site);
        Assert.Empty(plan.Transitions);

        // Не мовчки: пропуск описано — що, звідки, куди і чому.
        var skipped = Assert.Single(plan.Skipped);
        Assert.Same(period, skipped.Period);
        Assert.Equal(PeriodState.Grace, skipped.Current);
        Assert.Equal(PeriodState.Open, skipped.Computed);
        Assert.Contains("Reopen", SkippedPeriodTransition.Reason, StringComparison.Ordinal);

        // Стан не змінено — план нічого не застосовує.
        Assert.Equal(PeriodState.Grace, period.State);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.10")]
    public void Відсунуте_закриття_не_відкриває_Closed_назад_у_Grace()
    {
        var period = January(); // жорстке закриття 20 лютого
        period.AdvanceTo(PeriodState.Closed, SiteMidnight(2026, 3, 1));

        // Закриття відсунуто до 12 березня: за датами 1 березня — Grace.
        ChangePolicy(period, openOffsetDays: 0, graceOffsetDays: 5, hardCloseOffsetDays: 40);
        var now = SiteMidnight(2026, 3, 2);
        Assert.Equal(PeriodState.Grace, Calculator.Calculate(period, now, Site));

        // Відкрити закритий період — лише Reopen людини з причиною (ФВ-1.10).
        Assert.Empty(Calculator.Plan([period], now, Site));

        var skipped = Assert.Single(Calculator.PlanTransitions([period], now, Site).Skipped);
        Assert.Equal(PeriodState.Closed, skipped.Current);
        Assert.Equal(PeriodState.Grace, skipped.Computed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.10")]
    public void Відсунуте_відкриття_не_повертає_Open_у_Scheduled_а_вперед_план_іде_як_і_раніше()
    {
        var open = January();
        open.AdvanceTo(PeriodState.Open, SiteMidnight(2026, 1, 5));

        // Відкриття відсунуто на 10 днів: 5 січня за датами — Scheduled.
        ChangePolicy(open, openOffsetDays: 10, graceOffsetDays: 5, hardCloseOffsetDays: 20);

        // Контроль: сусідній період без зміни політики йде вперед, як і йшов.
        var scheduled = January();
        var now = SiteMidnight(2026, 1, 6);

        var plan = Calculator.PlanTransitions([open, scheduled], now, Site);

        var transition = Assert.Single(plan.Transitions);
        Assert.Same(scheduled, transition.Period);
        Assert.Equal(PeriodState.Open, transition.Target);

        var skipped = Assert.Single(plan.Skipped);
        Assert.Same(open, skipped.Period);
        Assert.Equal(PeriodState.Open, skipped.Current);
        Assert.Equal(PeriodState.Scheduled, skipped.Computed);
    }
}
