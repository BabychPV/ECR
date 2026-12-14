// tests/Ecr.Application.Tests/Projects/ProjectRolloverRulesTests.cs
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 5, §8.2; рішення 19-A, 28-A): чисті правила переходу року — код і назва наступника, «проєкт на
/// один календарний рік», стани рядка переходу.
/// </summary>
/// <remarks>
/// Мутації: у <c>NextYearText</c> прибрати <c>(?&lt;!\d)</c>/<c>(?!\d)</c> — червоний рядок «довше число не рік»;
/// повертати <c>replaced</c> без суфікса — червоний рядок «року немає».
/// </remarks>
public sealed class ProjectRolloverRulesTests
{
    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("LAND_2026", 2026, "LAND_2027")]          // рік у коді замінюється
    [InlineData("P2026Q", 2026, "P2027Q")]                // рік між літерами
    [InlineData("HSE2026_2026", 2026, "HSE2027_2027")]    // усі входження
    [InlineData("LAND", 2026, "LAND_2027")]               // року немає — суфікс
    [InlineData("LAND_2025", 2026, "LAND_2025_2027")]     // чужий рік не чіпається
    [InlineData("ID120265", 2026, "ID120265_2027")]       // довше число — не рік
    [InlineData("Звіт за 2026 рік", 2026, "Звіт за 2027 рік")]
    public void Рік_замінюється_а_без_року_додається_суфікс(string value, int year, string expected)
        => Assert.Equal(expected, ProjectRolloverNaming.NextYearText(value, year));

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Назва_змінюється_кожною_мовою_окремо()
    {
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Land 2026", ["ru"] = "Земля" });

        var next = ProjectRolloverNaming.NextYearName(name, 2026);

        Assert.Equal("Land 2027", next.Get("en"));
        Assert.Equal("Земля_2027", next.Get("ru"));
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("2026-01-01", "2026-12-31", true)]
    [InlineData("2026-03-01", "2026-12-31", true)]
    [InlineData("2026-07-01", "2027-06-30", false)]       // багаторічний пропускається
    [InlineData("2026-01-01", "2028-12-31", false)]
    public void Переходу_підлягає_лише_проєкт_на_один_календарний_рік(string start, string end, bool expected)
        => Assert.Equal(
            expected,
            ProjectRolloverNaming.IsSingleCalendarYear(
                DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture),
                DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Задовгий_код_наступника_не_пропонується()
    {
        var project = new Project(
            EcrCode.Create("P" + new string('A', 60)), new LocalizedText(new Dictionary<string, string> { ["en"] = "Long" }),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 1, PeriodKind.Monthly, 1, "Asia/Atyrau");

        Assert.Null(ProjectRolloverNaming.SuggestCode(project));
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Рядок_переходу_тримає_наступника_лише_у_стані_Created()
    {
        var at = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        var row = new ProjectRollover(7, 2027, at);

        row.MarkCreated(9, byUserId: null, at, new string('x', ProjectRollover.MaxMessageLength + 5));
        Assert.Equal(ProjectRolloverStatus.Created, row.Status);
        Assert.Equal(9, row.SuccessorProjectId);
        Assert.Null(row.CreatedByUserId);
        Assert.Equal(ProjectRollover.MaxMessageLength, row.Message!.Length);

        row.MarkActivated(at.AddDays(1));
        row.MarkActivated(at.AddDays(2));
        Assert.Equal(at.AddDays(1), row.ActivatedAt);

        row.MarkWithoutSuccessor(ProjectRolloverStatus.DeletedByUser, at.AddDays(3), null);
        Assert.Null(row.SuccessorProjectId);
        Assert.Equal(ProjectRolloverStatus.DeletedByUser, row.Status);
        row.MarkActivated(at.AddDays(4));
        Assert.Equal(at.AddDays(1), row.ActivatedAt);

        Assert.Throws<ArgumentOutOfRangeException>(() => row.MarkWithoutSuccessor(ProjectRolloverStatus.Created, at, null));

        // Повторне створення (дія «створити» після видалення) скидає активацію й нагадування.
        row.MarkCreated(11, byUserId: 3, at.AddDays(5), null);
        Assert.Null(row.ActivatedAt);
        Assert.Equal(3, row.CreatedByUserId);
    }

    /// <summary>§8.3: межа N — у поясі майданчика (Asia/Atyrau, UTC+5); після кінця року сама не створюється.</summary>
    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("2026-10-31T18:59:00Z", 60, false)] // 31.10 23:59 місцевого — рано
    [InlineData("2026-10-31T19:00:00Z", 60, true)]  // 01.11 00:00 місцевого = 31.12 − 60 днів
    [InlineData("2026-12-31T18:59:00Z", 60, true)]  // 31.12 23:59 місцевого — останній день року
    [InlineData("2026-12-31T19:00:00Z", 60, false)] // 01.01.2027 місцевого — рік завершився
    [InlineData("2026-12-29T18:59:00Z", 1, false)]  // N = 1: 29.12 23:59 місцевого — рано
    [InlineData("2026-12-29T19:00:00Z", 1, true)]   // N = 1: 30.12 00:00 місцевого
    public void Час_створювати_чернетку_рахується_в_поясі_майданчика(string utc, int leadDays, bool expected)
    {
        var now = DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(expected, ProjectRolloverRunner.IsDue(new DateOnly(2026, 12, 31), leadDays, now, "Asia/Atyrau"));
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("2026-12-17T18:59:00Z", false)] // 17.12 23:59 місцевого: до 1 січня 15 днів
    [InlineData("2026-12-17T19:00:00Z", true)]  // 18.12 00:00 місцевого: 14 днів
    [InlineData("2027-02-01T00:00:00Z", true)]  // рік уже почався — нагадати все одно треба
    public void Нагадування_за_K_днів_до_першого_січня_в_поясі_майданчика(string utc, bool expected)
    {
        var now = DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(expected, ProjectRolloverRunner.IsReminderDue(2027, 14, now, "Asia/Atyrau"));
        Assert.Equal(utc.StartsWith("2027", StringComparison.Ordinal), ProjectRolloverRunner.HasYearStarted(2027, now, "Asia/Atyrau"));
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Налаштування_переходу_зіпсоване_значення_дає_типове_а_попередження_активації_не_вигадуються()
    {
        Assert.Equal(60, ProjectRolloverSettings.ParseDays(null, ProjectRolloverSettings.DefaultLeadDays));
        Assert.Equal(60, ProjectRolloverSettings.ParseDays("0", ProjectRolloverSettings.DefaultLeadDays));
        Assert.Equal(60, ProjectRolloverSettings.ParseDays("367", ProjectRolloverSettings.DefaultLeadDays));
        Assert.Equal(366, ProjectRolloverSettings.ParseDays("366", ProjectRolloverSettings.DefaultLeadDays));
        Assert.Equal(14, ProjectRolloverSettings.ParseDays("x", ProjectRolloverSettings.DefaultReminderDays));

        Assert.Empty(ProjectRolloverHandlers.ActivationWarnings(new(Templates: 1, Routes: 1, StreamBindings: 0, PredecessorStreamBindings: 0, YearSourcesMissing: 0)));
        Assert.Equal(
            [ProjectRolloverHandlers.WarningNoTemplates, ProjectRolloverHandlers.WarningNoRoutes,
             ProjectRolloverHandlers.WarningStreamBindingsMissing, ProjectRolloverHandlers.WarningYearSourcesMissing],
            ProjectRolloverHandlers.ActivationWarnings(new(0, 0, 1, 2, 1)));
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Нагадування_позначається_раз_і_лише_для_неактивованої_створеної_чернетки()
    {
        var at = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var row = new ProjectRollover(10, 2027, at);
        Assert.False(row.MarkReminded(at)); // рішення ще не «Created»

        row.MarkCreated(11, byUserId: null, at, null);
        Assert.True(row.MarkReminded(at));
        Assert.False(row.MarkReminded(at.AddDays(1)));
        Assert.Equal(at, row.RemindedAt);

        var activated = new ProjectRollover(20, 2027, at);
        activated.MarkCreated(21, byUserId: null, at, null);
        activated.MarkActivated(at);
        Assert.False(activated.MarkReminded(at));
    }
}
