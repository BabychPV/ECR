using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects;

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 1): чиста реалізація <see cref="IProjectWindowResolver"/> — ЄДИНЕ місце виклику
/// <see cref="YearGraceWindow.For"/> у продукті.
/// </summary>
/// <remarks>
/// ⚠ Арифметика — та сама <see cref="YearGraceWindow.For"/>, тому для проєкту з власним числом результат побайтно той,
/// що давав прямий виклик доти. Нове лише одне: <c>WindowOffsetDays IS NULL</c> бере системне типове.
/// </remarks>
public sealed class ProjectWindowResolver : IProjectWindowResolver
{
    /// <summary>Екземпляр для викликачів без DI (статичні помічники, прямі конструювання в тестах).</summary>
    public static ProjectWindowResolver Instance { get; } = new();

    /// <inheritdoc />
    public ProjectWindow Resolve(ProjectWindowFacts project, int systemDefaultOffsetDays)
    {
        ArgumentNullException.ThrowIfNull(project);

        var zone = SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo();
        var (offset, source) = project.WindowOffsetDays is { } own
            ? (own, ProjectWindowSource.Project)
            : (systemDefaultOffsetDays, ProjectWindowSource.System);

        var grace = YearGraceWindow.For(project.PeriodEnd, offset, zone);
        var startsAt = Period.UtcBounds(project.PeriodStart, project.PeriodStart, zone).StartUtc;

        return new ProjectWindow(startsAt, grace.YearEndUtc, grace.EndsAtUtc, offset, source, grace);
    }

    /// <inheritdoc />
    public ProjectWindow ResolveTemplate(ProjectWindowFacts project, int systemDefaultOffsetDays, int? templateOffsetDays)
    {
        var window = Resolve(project, systemDefaultOffsetDays);
        if (templateOffsetDays is not { } own || own >= window.OffsetDays)
        {
            return window;
        }

        // Вужче за проєкт — той самий розрахунок із меншим числом (від'ємне — як 0, як і в YearGraceWindow.For).
        return Resolve(project with { WindowOffsetDays = Math.Max(0, own) }, systemDefaultOffsetDays) with
        {
            Source = window.Source,
        };
    }
}

/// <summary>Незмінне системне типове — для викликачів без DI і для тестів.</summary>
/// <param name="offsetDays">Типове зміщення.</param>
/// <param name="yearEndAutoReopen">Перемикач <c>Projects.YearEndAutoReopen</c> (типово увімкнено).</param>
public sealed class FixedProjectWindowDefaults(int offsetDays, bool yearEndAutoReopen = true) : IProjectWindowDefaults
{
    /// <summary>Вбудоване типове (<see cref="ProjectWindowSettings.DefaultOffsetDays"/>): рядка налаштування немає.</summary>
    public static FixedProjectWindowDefaults Builtin { get; } = new(ProjectWindowSettings.DefaultOffsetDays);

    /// <inheritdoc />
    public ValueTask<int> GetSystemOffsetDaysAsync(CancellationToken ct) => ValueTask.FromResult(offsetDays);

    /// <inheritdoc />
    public ValueTask<bool> GetYearEndAutoReopenAsync(CancellationToken ct) => ValueTask.FromResult(yearEndAutoReopen);

    /// <inheritdoc />
    public void Invalidate()
    {
    }
}

/// <summary>Зручні виклики резолвера з необов'язковими залежностями (прямі конструювання служб у тестах).</summary>
public static class ProjectWindowResolution
{
    /// <summary>
    /// Вікно одного проєкту. Системне типове читається ЛИШЕ коли проєкт його успадковує (власне число — без звернення
    /// навіть до кешу).
    /// </summary>
    /// <param name="resolver">Резолвер; <c>null</c> — <see cref="ProjectWindowResolver.Instance"/>.</param>
    /// <param name="defaults">Системне типове; <c>null</c> — <see cref="FixedProjectWindowDefaults.Builtin"/>.</param>
    /// <param name="project">Поля проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async ValueTask<ProjectWindow> ResolveAsync(
        this IProjectWindowResolver? resolver, IProjectWindowDefaults? defaults, ProjectWindowFacts project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);

        var systemDefault = project.WindowOffsetDays is null
            ? await SystemOffsetDaysAsync(defaults, ct).ConfigureAwait(false)
            : ProjectWindowSettings.DefaultOffsetDays;

        return (resolver ?? ProjectWindowResolver.Instance).Resolve(project, systemDefault) with
        {
            YearEndAutoReopen = await YearEndAutoReopenAsync(defaults, ct).ConfigureAwait(false),
        };
    }

    /// <summary>✎ project-window (етап 2): системний перемикач автоповернення з необов'язкового джерела.</summary>
    /// <param name="defaults">Джерело; <c>null</c> — увімкнено.</param>
    /// <param name="ct">Токен скасування.</param>
    public static ValueTask<bool> YearEndAutoReopenAsync(IProjectWindowDefaults? defaults, CancellationToken ct)
        => defaults is null ? ValueTask.FromResult(true) : defaults.GetYearEndAutoReopenAsync(ct);

    /// <summary>
    /// Вікно шаблону в проєкті (<see cref="IProjectWindowResolver.ResolveTemplate"/>); системне типове читається лише коли
    /// проєкт його успадковує.
    /// </summary>
    /// <param name="resolver">Резолвер; <c>null</c> — <see cref="ProjectWindowResolver.Instance"/>.</param>
    /// <param name="defaults">Системне типове; <c>null</c> — <see cref="FixedProjectWindowDefaults.Builtin"/>.</param>
    /// <param name="project">Поля проєкту.</param>
    /// <param name="templateOffsetDays">Зміщення шаблону; <c>null</c> — «як у проєкті».</param>
    /// <param name="ct">Токен скасування.</param>
    public static async ValueTask<ProjectWindow> ResolveTemplateAsync(
        this IProjectWindowResolver? resolver, IProjectWindowDefaults? defaults, ProjectWindowFacts project,
        int? templateOffsetDays, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);

        var systemDefault = project.WindowOffsetDays is null
            ? await SystemOffsetDaysAsync(defaults, ct).ConfigureAwait(false)
            : ProjectWindowSettings.DefaultOffsetDays;

        return (resolver ?? ProjectWindowResolver.Instance).ResolveTemplate(project, systemDefault, templateOffsetDays) with
        {
            YearEndAutoReopen = await YearEndAutoReopenAsync(defaults, ct).ConfigureAwait(false),
        };
    }

    /// <summary>Системне типове з необов'язкового джерела (раз на запит чи прогін).</summary>
    /// <param name="defaults">Джерело; <c>null</c> — <see cref="FixedProjectWindowDefaults.Builtin"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    public static ValueTask<int> SystemOffsetDaysAsync(IProjectWindowDefaults? defaults, CancellationToken ct)
        => (defaults ?? FixedProjectWindowDefaults.Builtin).GetSystemOffsetDaysAsync(ct);

    /// <summary>Резолвер або <see cref="ProjectWindowResolver.Instance"/>.</summary>
    /// <param name="resolver">Резолвер з DI чи <c>null</c>.</param>
    public static IProjectWindowResolver OrDefault(this IProjectWindowResolver? resolver)
        => resolver ?? ProjectWindowResolver.Instance;
}
