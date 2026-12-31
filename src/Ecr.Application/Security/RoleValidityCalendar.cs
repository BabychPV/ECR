// src/Ecr.Application/Security/RoleValidityCalendar.cs
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>Проєкт для календаря строків ролей: пояс і стан.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="TimeZoneId">Пояс проєкту (IANA).</param>
/// <param name="Status">Стан (чернетки пояс майданчика не визначають).</param>
public sealed record RoleValidityProject(int ProjectId, string TimeZoneId, ProjectStatus Status);

/// <summary>
/// P-1201-LIMITS (людина 01.12): у якій добі діють дати призначення ролі. Межа доби — МІСЦЕВА північ: у ролі з областю —
/// пояс її проєкту (<c>Project.TimeZoneId</c>, для кожного проєкту області окремо), у ролі на всі проєкти — пояс майданчика.
/// </summary>
/// <remarks>
/// ⛔ ЯВНЕ ПРАВИЛО для всіх призначень, і наявних, і нових (міграції немає: у базі лежать дати, а не моменти часу).
/// «До 05.12» діє весь день 05.12 місцевого часу й закінчується опівночі 05/06.12; доти межа була північчю UTC
/// (05:00 06.12 за Казахстаном). Межі включні (<see cref="RoleAssignment.IsEffectiveOn(DateOnly)"/>); літній час — за поясом.
/// <para>
/// ⚠ Пояс майданчика окремо не налаштовується: це пояс, СПІЛЬНИЙ для всіх не чернеткових проєктів установки (те саме правило,
/// що в журналі безпеки, <see cref="SiteZoneOf"/>). Пояси різні або проєктів немає — UTC, як було. Нерозпізнаний пояс — UTC.
/// </para>
/// </remarks>
public sealed class RoleValidityCalendar
{
    /// <summary>Пояс, коли пояса майданчика немає.</summary>
    public const string UtcZone = "UTC";

    private readonly DateTime utcNow;
    private readonly Dictionary<int, string> zoneOf;

    /// <summary>Календар на момент <paramref name="utcNow"/>.</summary>
    /// <param name="utcNow">Момент (UTC).</param>
    /// <param name="projects">Проєкти установки.</param>
    public RoleValidityCalendar(DateTime utcNow, IReadOnlyCollection<RoleValidityProject> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);

        this.utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        zoneOf = projects.ToDictionary(p => p.ProjectId, p => p.TimeZoneId);
        SiteZoneId = SiteZoneOf(projects.Select(p => (p.TimeZoneId, p.Status))) ?? UtcZone;
        SiteToday = DateIn(SiteZoneId);
    }

    /// <summary>Пояс майданчика (IANA) або <see cref="UtcZone"/>.</summary>
    public string SiteZoneId { get; }

    /// <summary>Сьогодні на майданчику — доба ролей без області.</summary>
    public DateOnly SiteToday { get; }

    /// <summary>Календар без проєктів: усі дати — UTC (призначення без меж, тестові підміни сховищ).</summary>
    /// <param name="utcNow">Момент (UTC).</param>
    public static RoleValidityCalendar Utc(DateTime utcNow) => new(utcNow, []);

    /// <summary>Пояс майданчика: спільний для всіх не чернеткових проєктів; різні чи жодного — <c>null</c>.</summary>
    /// <param name="projects">Пари «пояс, стан» проєктів.</param>
    public static string? SiteZoneOf(IEnumerable<(string Zone, ProjectStatus Status)> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);

        var zones = projects
            .Where(p => p.Status != ProjectStatus.Draft)
            .Select(p => p.Zone)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();
        return zones.Count == 1 ? zones[0] : null;
    }

    /// <summary>Сьогодні в проєкті; невідомий проєкт — доба майданчика.</summary>
    /// <param name="projectId">Проєкт.</param>
    public DateOnly TodayIn(int projectId)
        => zoneOf.TryGetValue(projectId, out var zone) ? DateIn(zone) : SiteToday;

    /// <summary>Чи діє призначення зараз: без області — на майданчику; з областю — бодай в одному її проєкті.</summary>
    /// <param name="assignment">Призначення.</param>
    public bool IsEffective(RoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        return IsEffective(assignment.ScopeJson, assignment.ValidFrom, assignment.ValidTo);
    }

    /// <summary>Те саме правило над збереженими стовпцями призначення (читачі, що беруть із бази не сутність).</summary>
    /// <param name="scopeJson">Збережена область; <c>null</c> — на всі проєкти.</param>
    /// <param name="validFrom">Початок дії.</param>
    /// <param name="validTo">Кінець дії.</param>
    public bool IsEffective(string? scopeJson, DateOnly? validFrom, DateOnly? validTo)
        => RoleAssignment.ScopedProjectIdsOf(scopeJson) is { Count: > 0 } projects
            ? projects.Any(p => RoleAssignment.IsWithin(validFrom, validTo, TodayIn(p)))
            : RoleAssignment.IsWithin(validFrom, validTo, SiteToday);

    /// <summary>Чи діє призначення зараз у проєкті; проєкт поза областю (чи <c>null</c>) — як <see cref="IsEffective(RoleAssignment)"/>.</summary>
    /// <param name="assignment">Призначення.</param>
    /// <param name="projectId">Проєкт.</param>
    public bool IsEffectiveIn(RoleAssignment assignment, int? projectId)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        return IsEffectiveIn(assignment.ScopeJson, assignment.ValidFrom, assignment.ValidTo, projectId);
    }

    /// <summary>Те саме над збереженими стовпцями призначення.</summary>
    /// <param name="scopeJson">Збережена область; <c>null</c> — на всі проєкти.</param>
    /// <param name="validFrom">Початок дії.</param>
    /// <param name="validTo">Кінець дії.</param>
    /// <param name="projectId">Проєкт.</param>
    public bool IsEffectiveIn(string? scopeJson, DateOnly? validFrom, DateOnly? validTo, int? projectId)
        => projectId is { } project && RoleAssignment.ScopedProjectIdsOf(scopeJson)?.Contains(project) == true
            ? RoleAssignment.IsWithin(validFrom, validTo, TodayIn(project))
            : IsEffective(scopeJson, validFrom, validTo);

    /// <summary>Чи сплив строк скрізь (останній день минув у кожному проєкті області / на майданчику).</summary>
    /// <param name="assignment">Призначення.</param>
    public bool IsExpired(RoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        return assignment.ValidTo is { } to
               && (assignment.ScopedProjectIds() is { Count: > 0 } projects
                   ? projects.All(p => to < TodayIn(p))
                   : to < SiteToday);
    }

    /// <summary>Область, звужена до проєктів, де призначення зараз діє; <c>null</c> — не діє в жодному.</summary>
    /// <param name="assignment">Призначення з областю.</param>
    /// <param name="scope">Розібрана область призначення.</param>
    public RoleAssignmentScope? EffectiveScope(RoleAssignment assignment, RoleAssignmentScope scope)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(scope);

        var projects = scope.ProjectIds.Where(p => assignment.IsEffectiveOn(TodayIn(p))).ToList();
        // ✎ Варіант B переходу року: власні межі періодів проєктів, що лишились, зберігаються (`RestrictedTo`).
        return scope.RestrictedTo(projects);
    }

    /// <summary>Пояси, за якими читаються дати призначення: майданчика або різні пояси проєктів області.</summary>
    /// <param name="scopeJson">Збережена область; <c>null</c> — усі проєкти.</param>
    public IReadOnlyList<string> ZonesOf(string? scopeJson)
    {
        var projects = scopeJson is null ? null : RoleAssignmentScope.TryParse(scopeJson)?.ProjectIds;
        return projects is not { Count: > 0 }
            ? [SiteZoneId]
            : [.. projects.Select(p => zoneOf.GetValueOrDefault(p, SiteZoneId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private DateOnly DateIn(string zoneId) => DateIn(zoneId, utcNow);

    /// <summary>The day of a moment in a time zone; an unknown zone counts as UTC.</summary>
    /// <param name="zoneId">Time zone (IANA).</param>
    /// <param name="utc">Moment (UTC).</param>
    internal static DateOnly DateIn(string zoneId, DateTime utc)
        => DateOnly.FromDateTime(
            SiteTimeZone.TryCreate(zoneId, out var zone)
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone.ToTimeZoneInfo())
                : utc);
}