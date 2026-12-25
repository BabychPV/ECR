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
    public Task Failure_with_no_later_calculation_is_shown()
        => new YearResultInApprovedMonthTests(sql).LastRecalculationFailsAsync();

    /// <remarks>Expected to be red with "The recalculation of 2099.. failed and the month keeps its old number, lastFailure is null".</remarks>
    [Fact]
    public Task Failure_of_a_month_stays_shown_after_another_month_is_calculated()
        => new YearResultInApprovedMonthTests(sql).OneMonthFailsAsync();
}
