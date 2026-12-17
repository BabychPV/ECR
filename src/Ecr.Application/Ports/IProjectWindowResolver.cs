using Ecr.Domain.Services;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (план 12.12, етап 2, §5.2 п. 1): вікно проєкту — ЄДИНЕ місце, де з полів проєкту й системного
/// типового зміщення рахується <c>PeriodStart → PeriodEnd + зміщення</c>.
/// </summary>
/// <remarks>
/// ⛔ Прямий виклик <see cref="YearGraceWindow.For"/> поза реалізацією цього порту заборонений
/// (<c>ProjectWindowResolverOnlyTests</c>, Architecture): доти вікно року будувалось приблизно в сімнадцяти місцях, і
/// зміна правила (успадкування системного типового) мала б пройти по кожному.
/// <para>
/// ⚠ Реалізація чиста: системне типове передає викликач, прочитавши його ОДИН раз на запит чи прогін задачі
/// (<see cref="IProjectWindowDefaults"/>), а не на рядок.
/// </para>
/// </remarks>
public interface IProjectWindowResolver
{
    /// <summary>Вікно проєкту.</summary>
    /// <param name="project">Поля проєкту.</param>
    /// <param name="systemDefaultOffsetDays">Системне типове зміщення (<c>Projects.WindowOffsetDays</c>).</param>
    public ProjectWindow Resolve(ProjectWindowFacts project, int systemDefaultOffsetDays);

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 2): вікно ШАБЛОНУ в проєкті — вікно проєкту, звужене власним зміщенням шаблону
    /// (<c>doc.ProjectTemplate.WindowOffsetDays</c>). Шаблон лише звужує: зміщення, більше за проєктне, не розширює вікно.
    /// </summary>
    /// <param name="project">Поля проєкту.</param>
    /// <param name="systemDefaultOffsetDays">Системне типове зміщення.</param>
    /// <param name="templateOffsetDays">Зміщення шаблону; <c>null</c> — «як у проєкті».</param>
    public ProjectWindow ResolveTemplate(ProjectWindowFacts project, int systemDefaultOffsetDays, int? templateOffsetDays);
}

/// <summary>Поля проєкту, з яких рахується вікно.</summary>
/// <param name="PeriodStart">Перший день проєкту (<c>Project.PeriodStart</c>).</param>
/// <param name="PeriodEnd">Останній день проєкту (<c>Project.PeriodEnd</c>).</param>
/// <param name="WindowOffsetDays">Власне зміщення проєкту; <c>null</c> — «як у системі».</param>
/// <param name="TimeZoneId">Пояс майданчика (IANA).</param>
public sealed record ProjectWindowFacts(DateOnly PeriodStart, DateOnly PeriodEnd, int? WindowOffsetDays, string TimeZoneId)
{
    /// <summary>Поля сутності проєкту.</summary>
    /// <param name="project">Проєкт.</param>
    public static ProjectWindowFacts Of(Domain.Entities.Documents.Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId);
    }
}

/// <summary>Звідки взято зміщення вікна.</summary>
public enum ProjectWindowSource
{
    /// <summary>Системне типове (<c>Project.WindowOffsetDays IS NULL</c>).</summary>
    System = 0,

    /// <summary>Власне значення проєкту.</summary>
    Project = 1,
}

/// <summary>Вікно проєкту: <c>[StartsAtUtc; EndsAtUtc)</c>, з них <c>[YearEndUtc; EndsAtUtc)</c> — пізні правки.</summary>
/// <param name="StartsAtUtc">Опівніч першого дня проєкту в поясі майданчика.</param>
/// <param name="YearEndUtc">Опівніч після останнього дня проєкту.</param>
/// <param name="EndsAtUtc">Кінець вікна, виключно.</param>
/// <param name="OffsetDays">Чинне зміщення, днів (своє або системне).</param>
/// <param name="Source">Звідки зміщення.</param>
/// <param name="Grace">
/// Те саме вікно формою <see cref="YearGraceWindow"/> — для правил станів періодів (<c>PeriodStateCalculator</c>), які
/// приймають саме її. Побайтно те, що давав прямий <see cref="YearGraceWindow.For"/> з тим самим числом.
/// </param>
public readonly record struct ProjectWindow(
    DateTime StartsAtUtc,
    DateTime YearEndUtc,
    DateTime EndsAtUtc,
    int OffsetDays,
    ProjectWindowSource Source,
    YearGraceWindow Grace)
{
    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 6): системний перемикач <see cref="ProjectWindowSettings.YearEndAutoReopenKey"/>
    /// — чи тримає вікно року закриті місяці в <c>Grace</c> і чи відкриває їх задача станів. Типово — так (як доти).
    /// </summary>
    public bool YearEndAutoReopen { get; init; } = true;

    /// <summary>
    /// Вікно для правил СТАНУ періодів проєкту (<c>PeriodStateCalculator.Calculate/Effective/PlanTransitions</c>):
    /// <see cref="Grace"/>, коли автоповернення ввімкнене; інакше те саме вікно з <c>HoldsYear = false</c> — місяців не тримає
    /// й не відкриває, але кінець вікна все одно закриває їх (✎ F-1, рішення власника 17.12: межа = min(політика, вікно)).
    /// Перерахунок, архівація й ручне відкриття беруть <see cref="Grace"/> / <see cref="EndsAtUtc"/> як доти.
    /// </summary>
    public YearGraceWindow? PeriodGrace => YearEndAutoReopen ? Grace : Grace with { HoldsYear = false };
}

/// <summary>
/// Системне типове зміщення вікна проєкту (<c>sys_ecr.SystemSetting</c>, ключ
/// <see cref="ProjectWindowSettings.OffsetDaysKey"/>), з коротким кешем на вузол.
/// </summary>
public interface IProjectWindowDefaults
{
    /// <summary>Чинне системне типове зміщення, днів (збережене або <see cref="ProjectWindowSettings.DefaultOffsetDays"/>).</summary>
    /// <param name="ct">Токен скасування.</param>
    public ValueTask<int> GetSystemOffsetDaysAsync(CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 2): чинний перемикач автоповернення після кінця року
    /// (<see cref="ProjectWindowSettings.YearEndAutoReopenKey"/>); рядка немає — увімкнено.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>За замовчуванням — увімкнено (джерела без цього налаштування, тести).</remarks>
    public ValueTask<bool> GetYearEndAutoReopenAsync(CancellationToken ct) => ValueTask.FromResult(true);

    /// <summary>Скидає кеш цього вузла після зміни значення.</summary>
    public void Invalidate();
}

/// <summary>Ключ і межі системного налаштування вікна проєкту.</summary>
public static class ProjectWindowSettings
{
    /// <summary>Ключ у <c>sys_ecr.SystemSetting</c>.</summary>
    public const string OffsetDaysKey = "Projects.WindowOffsetDays";

    /// <summary>✎ project-window (етап 2): ключ перемикача автоповернення закритих місяців після кінця року.</summary>
    public const string YearEndAutoReopenKey = "Projects.YearEndAutoReopen";

    /// <summary>
    /// Сире значення перемикача → чинне: лише <c>0</c>/<c>false</c> вимикає; рядка немає чи інше — увімкнено (як доти).
    /// </summary>
    /// <param name="raw">Значення колонки <c>Value</c>; <c>null</c> — рядка немає.</param>
    public static bool ParseFlag(string? raw)
        => raw?.Trim() is not ("0" or "false" or "False" or "FALSE");

    /// <summary>Типове зміщення — 90 днів (✎ 2026-12-17, рішення людини; було 45). Єдине місце значення; наявні проєкти мають власні числа з PW01.</summary>
    public const int DefaultOffsetDays = 90;

    /// <summary>Нижня межа: нуль — вікна після кінця року немає.</summary>
    public const int MinOffsetDays = 0;

    /// <summary>Верхня межа: десять років.</summary>
    public const int MaxOffsetDays = 3660;

    /// <summary>
    /// Збережене сире значення → чинне: не число чи поза межами — <see cref="DefaultOffsetDays"/> (рядок, змінений
    /// руками в обхід екрана, не робить вікно від'ємним чи безкінечним).
    /// </summary>
    /// <param name="raw">Значення колонки <c>Value</c>; <c>null</c> — рядка немає.</param>
    public static int Parse(string? raw)
        => int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var days)
           && days is >= MinOffsetDays and <= MaxOffsetDays
            ? days
            : DefaultOffsetDays;
}
