using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 3): правило шаблону документа в проєкті, прочитане ТИМ САМИМ запитом, що й стан
/// проєкту (підзапит до <c>doc.ProjectTemplate</c> і набору зсувів), — без окремого звернення на шляху правки.
/// </summary>
/// <remarks>
/// ⚠ Шаблон документа — той самий, що доти визначав прапорець «вікно року»: власний <c>Document.TemplateId</c>, а без
/// нього — шаблон версії періоду (<c>doc.fn_VersionOf</c>). Рядка немає — «як у проєкті».
/// </remarks>
public sealed class TemplateRuleRow
{
    /// <summary>Вид правила.</summary>
    public ProjectTemplateRuleKind Kind { get; init; }

    /// <summary>Зміщення вікна шаблону; <c>null</c> — «як у проєкті».</summary>
    public int? WindowOffsetDays { get; init; }

    /// <summary>Зсув відкриття набору помісячного правила.</summary>
    public int? OpenOffsetDays { get; init; }

    /// <summary>Зсув «пізніх правок» набору помісячного правила.</summary>
    public int? GraceOffsetDays { get; init; }

    /// <summary>Зсув закриття набору помісячного правила.</summary>
    public int? HardCloseOffsetDays { get; init; }

    /// <summary>✎ project-window (етап 2): перевизначення автоповернення на правилі; <c>null</c> — як у системі.</summary>
    public bool? YearEndAutoReopen { get; init; }

    /// <summary>Правило для домену.</summary>
    public TemplateRule ToRule()
        => ToRule(systemYearEndAutoReopen: true);

    /// <summary>Правило з чинним автоповерненням: своє на правилі або системне.</summary>
    /// <param name="systemYearEndAutoReopen">Системний перемикач.</param>
    public TemplateRule ToRule(bool systemYearEndAutoReopen)
        => new(
            Kind,
            OpenOffsetDays is { } open && GraceOffsetDays is { } grace && HardCloseOffsetDays is { } close
                ? new PeriodOffsets(open, grace, close)
                : null)
        {
            YearEndHold = YearEndAutoReopen ?? systemYearEndAutoReopen,
        };
}

/// <summary>Накладання правила шаблону на стан проєкту — спільне для всіх місць читання стану документа.</summary>
public static class TemplateRuleFacts
{
    /// <summary>
    /// Стан даних періоду документа: стан проєкту (до винятку документа), перерахований правилом шаблону, якщо воно
    /// змінює дані періоду (<see cref="TemplatePeriodRule.AffectsPeriodData"/>) і проєкт активний.
    /// </summary>
    /// <param name="projectState">Ефективний стан періоду проєкту.</param>
    /// <param name="rule">Правило шаблону (<c>null</c> — «як у проєкті»).</param>
    /// <param name="period">Період.</param>
    /// <param name="projectActive">Проєкт активний.</param>
    /// <param name="project">Поля проєкту для вікна.</param>
    /// <param name="resolver">Резолвер вікна.</param>
    /// <param name="defaults">Системне типове.</param>
    /// <param name="nowUtc">Момент рішення.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async ValueTask<PeriodState> PeriodStateAsync(
        PeriodState projectState,
        TemplateRuleRow? rule,
        Period? period,
        bool projectActive,
        ProjectWindowFacts project,
        IProjectWindowResolver? resolver,
        IProjectWindowDefaults? defaults,
        DateTime nowUtc,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);

        // Inherit і «річні дані» (HSE401) — дані періоду як у проєкті: жодного читання налаштування, ні вікна.
        if (rule is null || period is null || !projectActive || !TemplatePeriodRule.AffectsPeriodData(rule.Kind))
        {
            return projectState;
        }

        var window = await resolver.ResolveTemplateAsync(defaults, project, rule.WindowOffsetDays, ct).ConfigureAwait(false);
        return TemplatePeriodRule.PeriodData(
            projectState, rule.ToRule(window.YearEndAutoReopen), TemplateRulePeriod.Of(period), window.Grace,
            SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo(), nowUtc);
    }
}
