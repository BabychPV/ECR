using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A test does not take "today" or "this year" from UTC: the product goes by the day of the site, which is already the next one from
/// 19:00 UTC, and on 31 December the next year. Such a test is green all day and red in the evening (F438).
/// </summary>
/// <remarks>
/// <see cref="Known"/> holds the places written before this guard. The number of a file may only go down. NOT seen: a moment kept in a
/// variable whose day is taken later.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class TestTodayGuardTests
{
    /// <summary>File: how many such places it had when the guard was written.</summary>
    private static readonly Dictionary<string, int> Known = new(StringComparer.Ordinal)
    {
        ["tests/Ecr.Api.Tests/AirLimitsImportHttpTests.cs"] = 2,
        ["tests/Ecr.Api.Tests/CalcSubjectSourceYearsApiTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/DocumentPermitHistoryTests.StandIn.cs"] = 1,
        ["tests/Ecr.Api.Tests/DocumentVersionMigrationTests.KeptPathCost.cs"] = 1,
        ["tests/Ecr.Api.Tests/MethodologyStrictBackdatedApiTests.cs"] = 2,
        ["tests/Ecr.Api.Tests/MonthColumnRoutedWriteApiTests.StandIn.cs"] = 1,
        ["tests/Ecr.Api.Tests/MyPermitTasksApiTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/MyPermitTasksRunSqlTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/PeriodReopenTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/ProjectTasksApiTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/Security/ExpiredRoleReassignApiTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/Security/SimulationTargetCeilingApiTests.cs"] = 1,
        ["tests/Ecr.Api.Tests/StreamRulesAndPeriodReopenApiTests.cs"] = 1,
        ["tests/Ecr.Infrastructure.Tests/Jobs/AuditArchiveHorizonTests.cs"] = 2,
        ["tests/Ecr.Infrastructure.Tests/Jobs/PartitionEnsureYearTests.cs"] = 3,
        ["tests/Ecr.Infrastructure.Tests/Persistence/RowLockGateRaceTests.cs"] = 1,
        ["tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetPermitBaseTests.cs"] = 1,
        ["tests/Ecr.Infrastructure.Tests/Security/AccessProfileAssignmentRowsFingerprintTests.cs"] = 1,
        ["tests/Ecr.Scenarios.Tests/CalculationScenarios.cs"] = 2,
        ["tests/Ecr.Scenarios.Tests/DataEntryScenarios.cs"] = 1,
        ["tests/Ecr.Scenarios.Tests/DocumentConcurrencyScenarios.cs"] = 1,
        ["tests/Ecr.Scenarios.Tests/ImportAtomicityScenarios.cs"] = 1,
        ["tests/Ecr.Scenarios.Tests/ProjectAndPeriodScenarios.cs"] = 2,
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    public void A_test_takes_today_from_the_site_and_not_from_utc()
    {
        var files = SourceTree.Walk(Path.Combine(SourceTree.Root, "tests"))
            .Where(p => p.EndsWith(".cs", StringComparison.Ordinal))
            .Select(p => new SourceFile(Path.GetRelativePath(SourceTree.Root, p).Replace('\\', '/'), File.ReadAllText(p)))
            .ToList();
        Assert.True(files.Count > 500, $"Only {files.Count} test files were found: the search is broken.");

        var found = files.Select(f => (f.Path, Count: f.CodeLines().Sum(l => DayOfUtc().Count(l.Text))))
            .Where(f => f.Count > 0)
            .ToDictionary(f => f.Path, f => f.Count, StringComparer.Ordinal);
        var wrong = found.Keys.Union(Known.Keys)
            .Where(p => found.GetValueOrDefault(p) != Known.GetValueOrDefault(p))
            .Order(StringComparer.Ordinal)
            .Select(p => $"{p}: found {found.GetValueOrDefault(p)}, known {Known.GetValueOrDefault(p)}")
            .ToList();

        Assert.True(
            wrong.Count == 0,
            "A test takes the day or the year from UTC. Use SiteDay.Today(), or a fixed date with TestClock. Fewer than known: lower the number in TestTodayGuardTests.Known."
            + Environment.NewLine + string.Join(Environment.NewLine, wrong));
    }

    /// <summary>What the pattern sees, and what it leaves alone.</summary>
    [Theory]
    [InlineData("var today = DateOnly.FromDateTime(DateTime.UtcNow);", 1)]
    [InlineData("var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime);", 1)]
    [InlineData("var start = DateTime.UtcNow.Date.AddDays(-20);", 1)]
    [InlineData("year = DateTime.UtcNow.Year,", 1)]
    [InlineData("var day = DateTime.UtcNow.AddDays(-1).Date;", 1)]
    [InlineData("var today = DateTime.Today;", 1)]
    [InlineData("var asked = DateOnly.FromDateTime(DateTime.Now);", 1)]
    [InlineData("clock.UtcNow.Returns(DateTime.UtcNow);", 0)]
    [InlineData("var until = DateTime.UtcNow.AddHours(1);", 0)]
    [InlineData("var today = SiteDay.Today();", 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    public void The_pattern_sees_a_day_of_utc_and_nothing_else(string code, int expected) => Assert.Equal(expected, DayOfUtc().Count(code));

    /// <summary>At 19:00 UTC the site is in the next day, and on the last evening in the next year.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    public void The_day_of_the_site_begins_before_the_day_of_utc()
    {
        Assert.Equal(new DateOnly(2026, 12, 31), SiteDay.Of(new DateTime(2026, 12, 31, 18, 59, 59)));
        Assert.Equal(new DateOnly(2027, 1, 1), SiteDay.Of(new DateTime(2026, 12, 31, 19, 0, 0)));
    }

    [GeneratedRegex(
        @"\bDateOnly\.FromDateTime\(\s*DateTime(?:Offset)?\.(?:Utc)?Now\b|\bDateTime(?:Offset)?\.(?:Utc)?Now(?:\.Add\w+\([^()]*\))?\.(?:Date|Year|Month|Day)\b|\bDateTime\.Today\b",
        RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex DayOfUtc();
}
