using Ecr.Application.Calculations.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>fx-approved-month-later-input: for which months a script reads a month column.</summary>
public sealed class ScriptMonthIndexesTests
{
    /// <summary>The calculation is of June; <paramref name="months"/> are the months it may read.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "fx-approved-month-later-input")]
    [InlineData("var a = row.Hours[period.Month];", new[] { 6 })]
    [InlineData("var a = row.Hours[12];", new[] { 12 })]
    [InlineData("var a = row.Hours[period.Month - 1];", new[] { 5 })]
    [InlineData("var a = row.Hours[period.Month + 2];", new[] { 8 })]
    [InlineData("var a = row.Hours[period.Month] + row.Hours[1];", new[] { 1, 6 })]
    [InlineData("var m = period.Month; var a = row.Hours[m * 1];", new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })]
    public void The_months_a_script_may_read_are_known_or_any(string body, int[] months)
    {
        var script = ScriptTestKit.Compile("rows from T1; " + body + " output O1 : t = a;").Script!;

        var hours = Assert.Single(ScriptMonthIndexes.Of(script)!).Value;

        Assert.Equal(months, Enumerable.Range(1, 12).Where(m => hours.MayRead(m, calculated: 6)));
    }

    /// <summary>A month of another table is read the same way.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "fx-approved-month-later-input")]
    public void A_month_of_another_table_counts_too()
    {
        var found = ScriptMonthIndexes.OfPrinted("($cellMonth('T2', 'Fuel', 3) + $month('Hours', ([Period].Sequence - 1), FALSE))");

        Assert.True(found["fuel"].MayRead(3, calculated: 1));
        Assert.False(found["fuel"].MayRead(2, calculated: 1));
        Assert.True(found["Hours"].MayRead(1, calculated: 2));
        Assert.False(found["Hours"].MayRead(3, calculated: 2));
    }
}
