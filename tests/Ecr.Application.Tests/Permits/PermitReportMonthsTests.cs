// tests/Ecr.Application.Tests/Permits/PermitReportMonthsTests.cs
using Ecr.Application.Permits;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>Review of 24.12 (R1): only the approved months a changed permit window has a day in are named.</summary>
public sealed class PermitReportMonthsTests
{
    private static readonly PermitReportWindow Window = new("Form300", 1, "R-1", new(2026, 3, 1), new(2026, 6, 1));

    /// <summary>The window [1 March, 1 June) goes away: February and June have no day in it. Mutation: turn one comparison into "or equal".</summary>
    [Theory]
    [InlineData(202602, false)]
    [InlineData(202603, true)]
    [InlineData(202605, true)]
    [InlineData(202606, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Month_counts_only_with_a_day_in_the_window(int periodKey, bool expected)
    {
        PermitReportMonth[] months = [new("S1", periodKey, "Form300")];

        Assert.Equal(expected, Changed(months, [Window], []).Count == 1);
        Assert.Equal(expected, Changed(months, [], [Window]).Count == 1);
        Assert.Empty(Changed(months, [Window], [Window]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Number_and_ends_count_letter_for_letter_and_another_flag_does_not()
    {
        PermitReportMonth[] months = [new("S2", 202604, "Form300"), new("S1", 202604, "FORM300"), new("S1", 202604, "Form300"), new("S3", 202604, "Tox")];

        Assert.Equal([("S1", 202604), ("S2", 202604)], Changed(months, [Window], [Window with { PermitNumber = "r-1" }]));
        Assert.Equal(2, Changed(months, [Window], [Window with { ValidTo = new(2026, 5, 15) }]).Count);
    }

    private static IReadOnlyList<(string StreamCode, int PeriodKey)> Changed(
        PermitReportMonth[] months, PermitReportWindow[] before, PermitReportWindow[] after)
        => PermitReportMonths.Touched(months, PermitReportMonths.ChangedWindows(before, after));
}
