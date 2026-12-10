// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/ProjectScope.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ людина 10.12 (ПОСТІЙНО): рядок потоку зберігається й рахується ОДИН раз; проєкт бачить рядки свого періоду
/// (<c>PeriodStart…PeriodEnd</c> включно, дата рядка — колонка дати, інакше час події в поясі проєкту), що проходять УСІ
/// правила його фільтра обʼєкта. Рядок поза всіма проєктами — «поза проєктами» в ланцюгу стану.
/// </summary>
public static class ProjectScope
{
    /// <summary>Проєкти, що бачать рядок.</summary>
    /// <param name="rowDate">Дата рядка; <c>null</c> — за часом події.</param>
    /// <param name="sourceTimeUtc">Час події, UTC.</param>
    /// <param name="values">Значення рядка (без регістру імені).</param>
    /// <param name="links">Звʼязки потоку.</param>
    public static IReadOnlyList<int> ProjectsOf(
        DateTime? rowDate, DateTime sourceTimeUtc, IReadOnlyDictionary<string, object?> values, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(links);

        var result = new List<int>();
        foreach (var link in links)
        {
            var day = rowDate is { } date
                ? DateOnly.FromDateTime(date)
                : DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(sourceTimeUtc, DateTimeKind.Utc), SyncRange.Zone(link.TimeZoneId)));
            if (day >= link.PeriodStart && day <= link.PeriodEnd && RuleMatcher.PassesAll(link.Filter, values))
            {
                result.Add(link.ProjectId);
            }
        }

        return result;
    }

    /// <summary>
    /// review MED-2: пояс, у якому рахується період рядка без колонки дати, — пояс проєкту, що бачить рядок (найменший Id серед
    /// таких, як у <see cref="ProjectsOf"/>); рядок поза всіма проєктами — пояс проєкту з найменшим Id.
    /// </summary>
    /// <param name="sourceTimeUtc">Час події, UTC.</param>
    /// <param name="values">Значення рядка (без регістру імені).</param>
    /// <param name="links">Звʼязки потоку (непорожньо).</param>
    /// <exception cref="ArgumentException">Звʼязків немає.</exception>
    public static string ZoneOf(DateTime sourceTimeUtc, IReadOnlyDictionary<string, object?> values, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (links.Count == 0)
        {
            throw new ArgumentException("Потік не привʼязано до жодного проєкту.", nameof(links));
        }

        var ordered = links.OrderBy(l => l.ProjectId).ToList();
        var seeing = ProjectsOf(null, sourceTimeUtc, values, ordered);
        return (seeing.Count > 0 ? ordered.First(l => l.ProjectId == seeing[0]) : ordered[0]).TimeZoneId;
    }
}
