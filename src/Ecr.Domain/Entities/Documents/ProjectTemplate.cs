using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Documents;

/// <summary>
/// B74 (ADR <c>docs/build/ADR-B74-PROJECT-TEMPLATES.md</c>): шаблон, приєднаний до проєкту, і його чинна версія.
/// </summary>
/// <remarks>
/// ⚠ PT01 (P1) лише додає таблицю і тримає її в згоді з <c>Project.TemplateVersionId</c> (подвійний запис): кожен проєкт
/// має рівно один рядок — свій основний шаблон. Читачі переходять на неї в P2, другий шаблон з'являється в P3.
/// Сурогатний <see cref="Entity{TId}.Id"/> — <c>ResourceId</c> для гранту, звуженого до одного шаблону
/// (<c>ResourceKind.ProjectTemplate</c>, P3). Інваріант «версія належить шаблону» тримає складений FK
/// <c>(CurrentTemplateVersionId, TemplateId) → cfg.TemplateVersion(Id, TemplateId)</c>.
/// </remarks>
public sealed class ProjectTemplate : Entity<int>
{
    private ProjectTemplate() { }

    /// <summary>Приєднує шаблон до проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="currentTemplateVersionId">Чинна версія шаблону в проєкті.</param>
    /// <param name="ruleKind">
    /// ✎ project-window (етап 2): типове правило при приєднанні — <see cref="ProjectTemplateRuleKind.WholeWindowYearData"/>
    /// для шаблону з прапорцем <c>cfg.Template.YearEditWindow</c> у помісячному проєкті (<see cref="DefaultRuleKind"/>),
    /// інакше «як у проєкті».
    /// </param>
    public ProjectTemplate(
        int projectId, int templateId, int currentTemplateVersionId,
        ProjectTemplateRuleKind ruleKind = ProjectTemplateRuleKind.Inherit)
    {
        ProjectId = projectId;
        TemplateId = templateId;
        CurrentTemplateVersionId = currentTemplateVersionId;
        RuleKind = ruleKind is ProjectTemplateRuleKind.Inherit or ProjectTemplateRuleKind.WholeWindowYearData
                   or ProjectTemplateRuleKind.WholeWindowAll
            ? ruleKind
            : throw new ArgumentOutOfRangeException(
                nameof(ruleKind), ruleKind, "Помісячне правило задається SetRule — разом із набором зсувів.");
    }

    /// <summary>
    /// ✎ project-window (етап 2, план §5.1): типове правило шаблону при приєднанні до проєкту. Прапорець шаблону
    /// <c>cfg.Template.YearEditWindow</c> діє лише в помісячному проєкті (як доти <c>YearEditWindowFacts.Decide</c>).
    /// </summary>
    /// <param name="templateYearEditWindow">Прапорець шаблону.</param>
    /// <param name="projectKind">Вид періодів проєкту.</param>
    public static ProjectTemplateRuleKind DefaultRuleKind(bool templateYearEditWindow, Enums.PeriodKind projectKind)
        => templateYearEditWindow && projectKind == Enums.PeriodKind.Monthly
            ? ProjectTemplateRuleKind.WholeWindowYearData
            : ProjectTemplateRuleKind.Inherit;

    /// <summary>
    /// ✎ project-window (етап 2, план §5.1): змінює правило шаблону в проєкті.
    /// </summary>
    /// <param name="kind">Вид правила.</param>
    /// <param name="periodPolicyId">Набір зсувів — обов'язковий для <see cref="ProjectTemplateRuleKind.Monthly"/> і заборонений для решти.</param>
    /// <param name="windowOffsetDays">Власне зміщення вікна шаблону; <c>null</c> — «як у проєкті».</param>
    /// <param name="yearEndAutoReopen">Перевизначення автоповернення; <c>null</c> — «як у системі».</param>
    /// <param name="projectEffectiveOffsetDays">Чинне зміщення вікна проєкту (своє або системне).</param>
    /// <exception cref="ArgumentException">
    /// Набір зсувів не відповідає виду; зміщення шаблону від'ємне або ширше за вікно проєкту (вікно шаблону лише звужує).
    /// </exception>
    public void SetRule(
        ProjectTemplateRuleKind kind, int? periodPolicyId, int? windowOffsetDays, bool? yearEndAutoReopen,
        int projectEffectiveOffsetDays)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Невідомий вид правила шаблону.");
        }

        if ((kind == ProjectTemplateRuleKind.Monthly) != (periodPolicyId is not null))
        {
            throw new ArgumentException(
                "Набір зсувів обов'язковий для помісячного правила і заборонений для решти.", nameof(periodPolicyId));
        }

        EnsureWithinProject(windowOffsetDays, projectEffectiveOffsetDays);

        RuleKind = kind;
        PeriodPolicyId = periodPolicyId;
        WindowOffsetDays = windowOffsetDays;
        YearEndAutoReopen = yearEndAutoReopen;
    }

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 8): клон проєкту копіює правило шаблону джерела як є (зміщення проєкту клон бере
    /// те саме — «власне/як у системі» джерела, тож звуження лишається вузьким).
    /// </summary>
    /// <param name="source">Шаблон проєкту-джерела.</param>
    public void CopyRuleFrom(ProjectTemplate source)
    {
        ArgumentNullException.ThrowIfNull(source);

        RuleKind = source.RuleKind;
        PeriodPolicyId = source.PeriodPolicyId;
        WindowOffsetDays = source.WindowOffsetDays;
        YearEndAutoReopen = source.YearEndAutoReopen;
    }

    /// <summary>
    /// ✎ project-window (план §5.1): вікно шаблону НЕ ширше за вікно проєкту — зміщення шаблону ∈ [0; чинне зміщення проєкту].
    /// </summary>
    /// <param name="templateOffsetDays">Зміщення шаблону; <c>null</c> — «як у проєкті» (завжди припустиме).</param>
    /// <param name="projectEffectiveOffsetDays">Чинне зміщення проєкту.</param>
    /// <exception cref="ArgumentOutOfRangeException">Зміщення шаблону від'ємне або більше за проєктне.</exception>
    public static void EnsureWithinProject(int? templateOffsetDays, int projectEffectiveOffsetDays)
    {
        if (templateOffsetDays is { } own && (own < 0 || own > projectEffectiveOffsetDays))
        {
            throw new ArgumentOutOfRangeException(
                nameof(templateOffsetDays), own,
                $"Зміщення вікна шаблону має бути від 0 до чинного зміщення проєкту ({projectEffectiveOffsetDays}).");
        }
    }

    /// <summary>Проєкт.</summary>
    public int ProjectId { get; private set; }

    /// <summary>Шаблон (<c>cfg.Template.Id</c>).</summary>
    public int TemplateId { get; private set; }

    /// <summary>Чинна версія — за нею створюються нові періоди й документи цього шаблону.</summary>
    public int CurrentTemplateVersionId { get; private set; }

    /// <summary>
    /// ✎ project-window (етап 2): вид правила шаблону в проєкті — стан даних документа цього шаблону рахує
    /// <c>Services.TemplatePeriodRule</c> поверх стану проєкту.
    /// </summary>
    public ProjectTemplateRuleKind RuleKind { get; private set; }

    /// <summary>✎ project-window (M1): набір зсувів правила <see cref="ProjectTemplateRuleKind.Monthly"/>; для решти — <c>null</c>.</summary>
    public int? PeriodPolicyId { get; private set; }

    /// <summary>✎ project-window (M1): власне зміщення вікна шаблону, днів; <c>null</c> — «як у проєкті».</summary>
    public int? WindowOffsetDays { get; private set; }

    /// <summary>✎ project-window (M1): перевизначення автоповернення місяців після кінця року; <c>null</c> — «як у системі».</summary>
    public bool? YearEndAutoReopen { get; private set; }
}

/// <summary>✎ project-window (етап 2, M1): вид правила шаблону в проєкті (<c>doc.ProjectTemplate.RuleKind</c>).</summary>
public enum ProjectTemplateRuleKind : byte
{
    /// <summary>Як у проєкті.</summary>
    Inherit = 0,

    /// <summary>Помісячно зі зсувами з власної політики (<see cref="ProjectTemplate.PeriodPolicyId"/>).</summary>
    Monthly = 1,

    /// <summary>Усе вікно — річні дані (як прапорець <c>cfg.Template.YearEditWindow</c>, HSE401).</summary>
    WholeWindowYearData = 2,

    /// <summary>Усе вікно — всі дані документа.</summary>
    WholeWindowAll = 3,
}
