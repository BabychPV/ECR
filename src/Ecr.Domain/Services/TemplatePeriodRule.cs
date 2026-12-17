using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Domain.Services;

/// <summary>
/// ✎ project-window (план 12.12, етап 2, §5.2 п. 2): стан даних документа за правилом його шаблону в проєкті
/// (<see cref="ProjectTemplate.RuleKind"/>) — поверх стану проєкту, без окремої таблиці станів. Узагальнює
/// <see cref="YearEditWindowRule"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="ProjectTemplateRuleKind.Inherit"/> — стан проєкту без змін.</item>
/// <item><see cref="ProjectTemplateRuleKind.Monthly"/> — межі періоду з власного набору зсувів правила, обрізані вікном
/// (після кінця вікна — <c>Closed</c>).</item>
/// <item><see cref="ProjectTemplateRuleKind.WholeWindowYearData"/> — рівно чинна поведінка прапорця
/// <c>cfg.Template.YearEditWindow</c> (HSE401): лише річні дані таблиць, розкладених за роком; дані періоду — як у проєкті.</item>
/// <item><see cref="ProjectTemplateRuleKind.WholeWindowAll"/> — усі дані документа: відкрито до кінця року, «пізні правки»
/// до кінця вікна, потім закрито.</item>
/// </list>
/// Повторне відкриття періоду (<see cref="Period.ReopenedUntil"/>) піднімає <c>Closed → Grace</c>, як і в стані проєкту;
/// виняток документа (<see cref="DocumentPeriodReopenRule"/>) викличник застосовує після — так само, як доти.
/// <para>
/// ⚠ Правило діє лише в АКТИВНОМУ проєкті (як стани за датами, <c>A7-25</c>): чернетка лишається на збереженому стані.
/// </para>
/// </remarks>
public static class TemplatePeriodRule
{
    /// <summary>Чи змінює правило стан даних ПЕРІОДУ (клітинки періоду, місячні стовпці).</summary>
    /// <param name="kind">Вид правила.</param>
    public static bool AffectsPeriodData(ProjectTemplateRuleKind kind)
        => kind is ProjectTemplateRuleKind.Monthly or ProjectTemplateRuleKind.WholeWindowAll;

    /// <summary>
    /// Стан РІЧНИХ даних (таблиці, розкладені за роком) — <c>null</c>, коли правило їх окремо не задає (діє агрегат
    /// місяців, як доти).
    /// </summary>
    /// <param name="kind">Вид правила.</param>
    /// <param name="window">Вікно року екземпляра (кінець року + зміщення).</param>
    /// <param name="nowUtc">Момент рішення.</param>
    public static PeriodState? YearLevelData(ProjectTemplateRuleKind kind, YearGraceWindow window, DateTime nowUtc)
        => kind is ProjectTemplateRuleKind.WholeWindowYearData or ProjectTemplateRuleKind.WholeWindowAll
            ? YearEditWindowRule.State(nowUtc, window)
            : null;

    /// <summary>Стан даних ПЕРІОДУ документа за правилом шаблону.</summary>
    /// <param name="projectState">Ефективний стан періоду проєкту (до винятку документа).</param>
    /// <param name="rule">Правило шаблону в проєкті.</param>
    /// <param name="period">Період: дати й ручне повторне відкриття.</param>
    /// <param name="window">Вікно шаблону (вікно проєкту, звужене зміщенням шаблону).</param>
    /// <param name="siteTimeZone">Пояс майданчика.</param>
    /// <param name="nowUtc">Момент рішення.</param>
    public static PeriodState PeriodData(
        PeriodState projectState,
        TemplateRule rule,
        TemplateRulePeriod period,
        YearGraceWindow window,
        TimeZoneInfo siteTimeZone,
        DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(siteTimeZone);

        var state = rule.Kind switch
        {
            ProjectTemplateRuleKind.WholeWindowAll => YearEditWindowRule.State(nowUtc, window),
            ProjectTemplateRuleKind.Monthly when rule.Policy is { } policy
                => Monthly(policy, period, window, siteTimeZone, nowUtc, rule.YearEndHold),
            _ => projectState,
        };

        // Ручне повторне відкриття періоду — як у PeriodStateCalculator: Closed → Grace до `ReopenedUntil`.
        return AffectsPeriodData(rule.Kind)
               && state == PeriodState.Closed
               && period.ReopenedUntil is { } until
               && nowUtc < until
            ? PeriodState.Grace
            : state;
    }

    /// <summary>Межі періоду з набору зсувів правила, обрізані вікном шаблону.</summary>
    private static PeriodState Monthly(
        PeriodOffsets policy, TemplateRulePeriod period, YearGraceWindow window, TimeZoneInfo zone, DateTime nowUtc, bool hold)
    {
        // Та сама арифметика, що Period.RecomputeBoundaries: зсуви від початку/кінця періоду, опівніч у поясі майданчика.
        var opensAt = Midnight(period.Start.AddDays(policy.OpenOffsetDays), zone);
        var graceAt = GraceAt(policy, period, window, zone);
        var closesAt = Min(Midnight(period.End.AddDays(policy.HardCloseOffsetDays), zone), window.EndsAtUtc);

        if (nowUtc < opensAt)
        {
            return PeriodState.Scheduled;
        }

        if (nowUtc < graceAt)
        {
            return PeriodState.Open;
        }

        if (nowUtc < closesAt)
        {
            return PeriodState.Grace;
        }

        // D-204 (варіант «б»): у вікні року періоди цього року тримаються в Grace — те саме правило, що в стані проєкту
        // (YearGraceWindow.HoldsInGrace); після кінця вікна — Closed.
        return hold && window.Contains(nowUtc) && period.End <= window.ProjectEnd ? PeriodState.Grace : PeriodState.Closed;
    }

    /// <summary>
    /// ✎ campaign-attention (рішення власника 16.12, п. 2–3): строк подання даних ПЕРІОДУ документа за правилом його шаблону —
    /// момент <c>Open → Grace</c> (виключно), з якого правки вже «пізні». <c>null</c> — правило даних періоду не змінює
    /// (<see cref="ProjectTemplateRuleKind.Inherit"/>, <see cref="ProjectTemplateRuleKind.WholeWindowYearData"/>, помісячне без
    /// набору зсувів): строк — проєктний (<c>Period.ComputedGraceAt</c>).
    /// </summary>
    /// <param name="rule">Правило шаблону в проєкті.</param>
    /// <param name="period">Період.</param>
    /// <param name="window">Вікно шаблону.</param>
    /// <param name="siteTimeZone">Пояс майданчика.</param>
    /// <remarks>
    /// ⛔ Та сама арифметика, що й у <see cref="PeriodData"/>: помісячне — опівніч <c>PeriodEnd + GraceOffsetDays</c> набору
    /// правила, обрізана кінцем вікна шаблону; «усе вікно, всі дані» — кінець року вікна (<see cref="YearEditWindowRule"/>:
    /// <c>Open</c> до кінця року). Друга копія розійшлася б зі станом, який бачить редактор.
    /// </remarks>
    public static DateTime? SubmissionDeadlineUtc(
        TemplateRule rule, TemplateRulePeriod period, YearGraceWindow window, TimeZoneInfo siteTimeZone)
    {
        ArgumentNullException.ThrowIfNull(siteTimeZone);

        return rule.Kind switch
        {
            ProjectTemplateRuleKind.WholeWindowAll => window.YearEndUtc,
            ProjectTemplateRuleKind.Monthly when rule.Policy is { } policy => GraceAt(policy, period, window, siteTimeZone),
            _ => null,
        };
    }

    /// <summary>Початок «пізніх правок» помісячного правила: опівніч <c>PeriodEnd + GraceOffsetDays</c>, не пізніше кінця вікна.</summary>
    private static DateTime GraceAt(PeriodOffsets policy, TemplateRulePeriod period, YearGraceWindow window, TimeZoneInfo zone)
        => Min(Midnight(period.End.AddDays(policy.GraceOffsetDays), zone), window.EndsAtUtc);

    private static DateTime Midnight(DateOnly day, TimeZoneInfo zone) => Period.UtcBounds(day, day, zone).StartUtc;

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}

/// <summary>Зсуви набору політики помісячного правила (<c>doc.PeriodPolicy</c>).</summary>
/// <param name="OpenOffsetDays">Відкриття — від першого дня періоду.</param>
/// <param name="GraceOffsetDays">Початок «пізніх правок» — від останнього дня періоду.</param>
/// <param name="HardCloseOffsetDays">Закриття — від останнього дня періоду.</param>
public readonly record struct PeriodOffsets(int OpenOffsetDays, int GraceOffsetDays, int HardCloseOffsetDays);

/// <summary>Правило шаблону в проєкті для <see cref="TemplatePeriodRule"/>.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="Policy">Набір зсувів (лише <see cref="ProjectTemplateRuleKind.Monthly"/>).</param>
public readonly record struct TemplateRule(ProjectTemplateRuleKind Kind, PeriodOffsets? Policy = null)
{
    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 6): чи тримає вікно року місяці помісячного правила в <c>Grace</c> після кінця
    /// року (автоповернення: своє на правилі або системне). Типово — так (як доти).
    /// </summary>
    public bool YearEndHold { get; init; } = true;

    /// <summary>«Як у проєкті».</summary>
    public static TemplateRule Inherit => new(ProjectTemplateRuleKind.Inherit);
}

/// <summary>Період для <see cref="TemplatePeriodRule"/>.</summary>
/// <param name="Start">Перший день періоду.</param>
/// <param name="End">Останній день періоду, включно.</param>
/// <param name="ReopenedUntil">Ручне повторне відкриття періоду (<see cref="Period.ReopenedUntil"/>).</param>
public readonly record struct TemplateRulePeriod(DateOnly Start, DateOnly End, DateTime? ReopenedUntil = null)
{
    /// <summary>Поля періоду проєкту.</summary>
    /// <param name="period">Період.</param>
    public static TemplateRulePeriod Of(Period period)
    {
        ArgumentNullException.ThrowIfNull(period);
        return new TemplateRulePeriod(period.PeriodStart, period.PeriodEnd, period.ReopenedUntil);
    }
}
