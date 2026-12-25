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
}
