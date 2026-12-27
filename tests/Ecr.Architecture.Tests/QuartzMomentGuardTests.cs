// tests/Ecr.Architecture.Tests/QuartzMomentGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// F18: the clock of the program (<c>IClock</c>) follows the database, Quartz fires by the clock of the machine. Every moment given to Quartz
/// comes from <c>QuartzMoment.After</c>: any other one is minutes off when the two clocks differ.
/// </summary>
public sealed class QuartzMomentGuardTests
{
    /// <summary>A moment given to a trigger that is not from the one place.</summary>
    private static readonly Regex Other = new(
        @"\.(StartAt|EndAt)\((?!\s*QuartzMoment\.After\()", RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "F18")]
    public void Every_moment_given_to_Quartz_is_of_the_machine()
    {
        var texts = SourceTree.Production()
            .Select(f => (f.Path, Text: string.Join('\n', f.CodeLines().Select(l => l.Text))))
            .ToList();

        Assert.Contains(texts, f => f.Text.Contains(".StartAt(", StringComparison.Ordinal));
        var found = texts.Where(f => Other.IsMatch(f.Text)).Select(f => $"{f.Path}: {Other.Count(f.Text)}").ToList();
        Assert.True(found.Count == 0, "A trigger with a moment that is not QuartzMoment.After(delay):\n" + string.Join("\n", found));
    }

    [Theory]
    [InlineData("builder.StartAt(new DateTimeOffset(clock.UtcNow, TimeSpan.Zero).Add(delay))", true)]
    [InlineData("builder.StartAt(startAt)", true)]
    [InlineData("builder\n.StartAt(\nQuartzMoment.After(delay))", false)]
    [InlineData("builder.StartNow()", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "F18")]
    public void The_guard_sees_it(string text, bool found) => Assert.Equal(found, Other.IsMatch(text));
}
