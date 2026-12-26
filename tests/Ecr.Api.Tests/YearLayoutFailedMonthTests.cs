using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep A-4: in a document with the months in columns the state of the calculation asks only for failures after the newest run of any month
/// of the year. A month whose recalculation failed must stay named when another month is calculated after it.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "sweep-A-4")]
public sealed class YearLayoutFailedMonthTests(SqlServerFixture sql)
{
    /// <summary>Control: a failure with nothing after it is shown. Green before the fix.</summary>
    [Fact]
    public async Task Failure_with_no_later_calculation_is_shown()
    {
        var (month, shown, status) = await new YearResultInApprovedMonthTests(sql).LastRecalculationFailsAsync();

        Assert.True(shown, $"The recalculation of {month} failed and the month keeps its old number, lastFailure is null: {status}");
    }

    /// <summary>
    /// The header changes and the recalculation ends without a result, however it ends: the month is out of date until the next calculation
    /// that succeeds.
    /// </summary>
    [Theory]
    [InlineData(JobEnd.FailsForGood)]
    [InlineData(JobEnd.IsCancelled)]
    [InlineData(JobEnd.IsLost)]
    public async Task Month_whose_recalculation_ends_without_a_result_is_out_of_date_until_the_next_one(JobEnd end)
    {
        var (withoutResult, calculated) = await new YearResultInApprovedMonthTests(sql).HeaderChangeWithoutResultAsync(end);

        Assert.True(withoutResult, $"The recalculation ended with {end}, May keeps the old number and looks calculated.");
        Assert.False(calculated, "May was calculated after the change and is still out of date.");
    }

    /// <remarks>Red before the fix with "The recalculation of 2099.. failed and the month keeps its old number, lastFailure is null".</remarks>
    [Fact]
    public async Task Failure_of_a_month_stays_shown_after_another_month_is_calculated()
    {
        var (month, shown, status) = await new YearResultInApprovedMonthTests(sql).OneMonthFailsAsync();

        Assert.True(shown, $"The recalculation of {month} failed and the month keeps its old number, lastFailure is null: {status}");
    }
}
