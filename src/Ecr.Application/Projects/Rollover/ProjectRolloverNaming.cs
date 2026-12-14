// src/Ecr.Application/Projects/Rollover/ProjectRolloverNaming.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects.Rollover;

/// <summary>
/// ✎ project-window (етап 5, §8.2; рішення 19-A, 28-A): чисті правила переходу року — чи підлягає проєкт переходу, код і
/// назва наступника.
/// </summary>
public static class ProjectRolloverNaming
{
    /// <summary>Проєкт на один календарний рік: початок і кінець — в одному році (багаторічний пропускається).</summary>
    /// <param name="periodStart">Перший день.</param>
    /// <param name="periodEnd">Останній день.</param>
    public static bool IsSingleCalendarYear(DateOnly periodStart, DateOnly periodEnd)
        => periodStart.Year == periodEnd.Year && periodEnd.Year < LastYear;

    private const int LastYear = 9999;

    /// <summary>
    /// Рік у тексті замінюється наступним; року немає — суфікс <c>_РРРР</c>. Рік — рівно чотири цифри року попередника,
    /// не частина довшого числа.
    /// </summary>
    /// <param name="value">Код або назва попередника.</param>
    /// <param name="year">Рік попередника.</param>
    public static string NextYearText(string value, int year)
    {
        ArgumentNullException.ThrowIfNull(value);

        var from = year.ToString("D4", CultureInfo.InvariantCulture);
        var to = (year + 1).ToString("D4", CultureInfo.InvariantCulture);
        var replaced = Regex.Replace(
            value, $@"(?<!\d){from}(?!\d)", to, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        return string.Equals(replaced, value, StringComparison.Ordinal) ? $"{value}_{to}" : replaced;
    }

    /// <summary>Назва наступника: те саме правило кожною мовою.</summary>
    /// <param name="name">Назва попередника.</param>
    /// <param name="year">Рік попередника.</param>
    public static LocalizedText NextYearName(LocalizedText name, int year)
    {
        ArgumentNullException.ThrowIfNull(name);

        return new LocalizedText(name.Values.ToDictionary(
            pair => pair.Key, pair => NextYearText(pair.Value, year), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Пропонований код наступника; <c>null</c> — не вміщається в правило коду (задовгий).</summary>
    /// <param name="project">Попередник.</param>
    public static string? SuggestCode(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var code = NextYearText(project.Code, project.PeriodStart.Year);
        return EcrCode.TryCreate(code, out _) ? code : null;
    }
}
