using Ecr.Application.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>The mark stands in the record of every cell a calculation has written, so its length is paid for each of them.</summary>
[Trait("Requirement", "fx-approve-outdated-mark-stays")]
public sealed class CalculationMarkTests
{
    /// <summary>10 characters are 20 bytes in the journal: 3.5 MB in a year of 175,938 records.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [InlineData(202601, "2026-03-05T10:00:00.000Z")]
    [InlineData(202612, "2071-12-31T23:59:59.999Z")]
    [InlineData(202612, "2000-01-01T00:00:00.000Z")]
    public void The_mark_of_a_record_is_ten_characters_long(int periodKey, string startedAt)
        => Assert.Equal(
            10,
            CalculationMark.Of(
                periodKey,
                DateTime.Parse(startedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal)).Length);

    /// <summary>The journal compares marks letter by letter: a later month and a later millisecond are greater, and every millisecond has its own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public void Marks_are_in_the_order_of_the_months_and_of_the_moments()
    {
        var at = new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);
        string[] moments = [.. new[] { 0, 1, 2, 35, 36, 37, 1_296, 86_400_000, int.MaxValue }.Select(ms => CalculationMark.StartOf(at, ms))];
        string[] months = [.. Enumerable.Range(202601, 12).Select(CalculationMark.MonthOf)];

        foreach (var ordered in new[] { moments, months })
        {
            Assert.Equal(ordered.Distinct().Order(StringComparer.Ordinal), ordered);
        }

        Assert.Equal(CalculationMark.StartOf(at.AddMilliseconds(1)), CalculationMark.StartOf(at, 1));
        Assert.Equal(CalculationMark.StartOf(at), CalculationMark.StartOf(at.AddTicks(9_999)));
        Assert.Equal(8, CalculationMark.StartOf(DateTime.MinValue, -1).Length); // The moment of an approval that is not known.
        Assert.Equal(CalculationMark.Pattern.Length, CalculationMark.Of(202603, at).Length);
    }
}
