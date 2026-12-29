// tests/Ecr.Domain.Tests/Services/MonthColumnFitTests.cs
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Xunit;

namespace Ecr.Domain.Tests.Services;

/// <summary>F250: which periods have a place for columns of single months.</summary>
public sealed class MonthColumnFitTests
{
    [Theory]
    [InlineData(PeriodKind.Monthly, true)]
    [InlineData(PeriodKind.Yearly, true)]
    [InlineData(PeriodKind.Quarterly, false)]
    [InlineData(PeriodKind.Custom, false)]
    [Trait("Finding", "F250")]
    public void Only_a_month_and_a_year_have_a_place_for_month_columns(PeriodKind kind, bool holds)
        => Assert.Equal(holds, MonthColumnFit.Holds(kind));

    /// <summary>A new kind of period has to be decided here, not to pass by itself.</summary>
    [Fact]
    [Trait("Finding", "F250")]
    public void Every_kind_of_period_is_decided() => Assert.Equal(4, Enum.GetValues<PeriodKind>().Length);
}
