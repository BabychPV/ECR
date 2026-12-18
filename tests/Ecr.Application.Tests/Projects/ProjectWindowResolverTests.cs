// tests/Ecr.Application.Tests/Projects/ProjectWindowResolverTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Services;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (план 12.12, етап 2, §5.2 п. 1): <see cref="ProjectWindowResolver"/> — вікно проєкту з власного чи
/// системного зміщення, побайтно те, що давав прямий <see cref="YearGraceWindow.For"/> із тим самим числом.
/// </summary>
/// <remarks>
/// Мутації (локально): брати системне типове й для проєкту з власним числом — червоні «власне_не_зрушує»;
/// рахувати початок від PeriodEnd — червоне «межі_в_поясі_UTC+5».
/// </remarks>
public sealed class ProjectWindowResolverTests
{
    // Asia/Atyrau = UTC+05:00 без переходів: опівніч 01.01.2027 майданчика = 31.12.2026 19:00 UTC.
    private const string Site = "Asia/Atyrau";
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById(Site);

    private static readonly ProjectWindowResolver Resolver = ProjectWindowResolver.Instance;

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(180)]
    [InlineData(400)]
    public void Власне_зміщення_дає_побайтно_те_саме_вікно_що_прямий_For(int offset)
    {
        var window = Resolver.Resolve(Year2026(offset), systemDefaultOffsetDays: 7);

        var direct = YearGraceWindow.For(new DateOnly(2026, 12, 31), offset, Zone);
        Assert.Equal(direct, window.Grace);
        Assert.Equal(direct.YearEndUtc, window.YearEndUtc);
        Assert.Equal(direct.EndsAtUtc, window.EndsAtUtc);
        Assert.Equal(offset, window.OffsetDays);
        Assert.Equal(ProjectWindowSource.Project, window.Source);
        Assert.Equal(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc).AddDays(offset), window.EndsAtUtc);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(180)]
    [InlineData(400)]
    public void Успадковане_зміщення_береться_з_системного_типового(int systemDefault)
    {
        var window = Resolver.Resolve(Year2026(null), systemDefault);

        Assert.Equal(YearGraceWindow.For(new DateOnly(2026, 12, 31), systemDefault, Zone), window.Grace);
        Assert.Equal(systemDefault, window.OffsetDays);
        Assert.Equal(ProjectWindowSource.System, window.Source);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Типове_зміщення_без_власного_числа_і_без_рядка_налаштування_дорівнює_90()
    {
        // ✎ 2026-12-17 (рішення людини): норма — 90 днів, було 45. Значення береться з єдиної константи, не з літерала.
        Assert.Equal(90, ProjectWindowSettings.DefaultOffsetDays);
        Assert.Equal(90, ProjectWindowSettings.Parse(null));

        var inherits = Resolver.Resolve(new ProjectWindowFacts(new(2026, 1, 1), new(2026, 12, 31), null, Site),
            ProjectWindowSettings.Parse(null));
        var own45 = Resolver.Resolve(Year2026(45), ProjectWindowSettings.Parse(null));

        Assert.Equal(new DateTime(2027, 3, 31, 19, 0, 0, DateTimeKind.Utc), inherits.EndsAtUtc);
        Assert.Equal(new DateTime(2027, 2, 14, 19, 0, 0, DateTimeKind.Utc), own45.EndsAtUtc);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Межі_в_поясі_UTC_плюс_5_а_не_в_UTC()
    {
        var window = Resolver.Resolve(Year2026(45), systemDefaultOffsetDays: 45);

        // Опівніч 01.01.2026 майданчика = 31.12.2025 19:00 UTC; кінець року — 31.12.2026 19:00 UTC.
        Assert.Equal(new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), window.StartsAtUtc);
        Assert.Equal(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc), window.YearEndUtc);
        Assert.Equal(new DateTime(2027, 2, 14, 19, 0, 0, DateTimeKind.Utc), window.EndsAtUtc);
        Assert.Equal(DateTimeKind.Utc, window.StartsAtUtc.Kind);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Високосний_рік_рахує_29_лютого()
    {
        // 2028 — високосний: 01.01.2028 + 60 днів = опівніч 01.03.2028 майданчика = 29.02 19:00 UTC
        // (без 29 лютого було б 02.03 майданчика).
        var leap = Resolver.Resolve(new ProjectWindowFacts(new(2027, 1, 1), new(2027, 12, 31), 60, Site), 45);
        Assert.Equal(new DateTime(2028, 2, 29, 19, 0, 0, DateTimeKind.Utc), leap.EndsAtUtc);

        var year2028 = Resolver.Resolve(new ProjectWindowFacts(new(2028, 1, 1), new(2028, 12, 31), null, Site), 45);
        Assert.Equal(new DateTime(2027, 12, 31, 19, 0, 0, DateTimeKind.Utc), year2028.StartsAtUtc);
        Assert.Equal(366, (year2028.YearEndUtc - year2028.StartsAtUtc).TotalDays);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Зміна_системного_типового_зрушує_лише_проєкти_без_власного_числа()
    {
        var inherits = Year2026(null);
        var own45 = Year2026(45);

        var inheritsBefore = await Resolver.ResolveAsync(new FixedProjectWindowDefaults(45), inherits, CancellationToken.None);
        var ownBefore = await Resolver.ResolveAsync(new FixedProjectWindowDefaults(45), own45, CancellationToken.None);
        var inheritsAfter = await Resolver.ResolveAsync(new FixedProjectWindowDefaults(10), inherits, CancellationToken.None);
        var ownAfter = await Resolver.ResolveAsync(new FixedProjectWindowDefaults(10), own45, CancellationToken.None);

        Assert.Equal(inheritsBefore, ownBefore with { Source = ProjectWindowSource.System });
        Assert.Equal(ownBefore, ownAfter);
        Assert.Equal(inheritsBefore.EndsAtUtc.AddDays(-35), inheritsAfter.EndsAtUtc);
        Assert.Equal(10, inheritsAfter.OffsetDays);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Власне_число_не_читає_системне_типове()
    {
        var defaults = new CountingDefaults(10);

        await ((IProjectWindowResolver?)null).ResolveAsync(defaults, Year2026(45), CancellationToken.None);
        Assert.Equal(0, defaults.Reads);

        await ((IProjectWindowResolver?)null).ResolveAsync(defaults, Year2026(null), CancellationToken.None);
        Assert.Equal(1, defaults.Reads);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(null, 45, 45)]      // як у проєкті
    [InlineData(10, 45, 10)]        // вужче — своє
    [InlineData(0, 45, 0)]
    [InlineData(45, 45, 45)]        // рівне — вікно проєкту
    [InlineData(400, 45, 45)]       // ширше — не розширює (валідація відмовляє раніше; резолвер лише звужує)
    [InlineData(30, null, 30)]      // проєкт успадковує системне 45
    public void Вікно_шаблону_лише_звужує_вікно_проєкту(int? template, int? project, int expected)
    {
        var facts = Year2026(project);
        var window = Resolver.ResolveTemplate(facts, systemDefaultOffsetDays: 45, template);
        var projectWindow = Resolver.Resolve(facts, systemDefaultOffsetDays: 45);

        Assert.Equal(expected, window.OffsetDays);
        Assert.True(window.EndsAtUtc <= projectWindow.EndsAtUtc);
        Assert.Equal(projectWindow.Source, window.Source);
        if (template is null || template >= projectWindow.OffsetDays)
        {
            Assert.Equal(projectWindow, window);
        }
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(null, 90)]
    [InlineData("", 90)]
    [InlineData("abc", 90)]
    [InlineData("-1", 90)]
    [InlineData("3661", 90)]
    [InlineData("0", 0)]
    [InlineData("90", 90)]
    [InlineData("3660", 3660)]
    public void Налаштування_поза_межами_дає_типове_90(string? raw, int expected)
        => Assert.Equal(expected, ProjectWindowSettings.Parse(raw));

    private static ProjectWindowFacts Year2026(int? own) => new(new(2026, 1, 1), new(2026, 12, 31), own, Site);

    private sealed class CountingDefaults(int value) : IProjectWindowDefaults
    {
        public int Reads { get; private set; }

        public ValueTask<int> GetSystemOffsetDaysAsync(CancellationToken ct)
        {
            Reads++;
            return ValueTask.FromResult(value);
        }

        public void Invalidate()
        {
        }
    }
}
