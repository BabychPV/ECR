// tests/Ecr.Application.Tests/Calculations/MonthColumnCodesTests.cs
using Ecr.Application.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>ms-bindings-month-metadata: naming of month columns that the template does not link, a setting of the installation.</summary>
public sealed class MonthColumnCodesTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData(null, "OUT_M02")]
    [InlineData("  ", "OUT_M02")]
    [InlineData("{code}_M{month:00}", "OUT_M02")]
    [InlineData("{code}_{month}", "OUT_2")]
    [InlineData("M{month:00}_{code}", "M02_OUT")]
    [InlineData("R_{code}_P{month}X", "R_OUT_P2X")]
    public void A_code_is_built_and_read_back(string? pattern, string expected)
    {
        var codes = MonthColumnCodes.From(pattern);

        Assert.Equal(expected, codes.CodeOf("OUT", 2));
        Assert.Equal("OUT", codes.NameOf(expected, 2));
        Assert.Equal("out", codes.NameOf(codes.CodeOf("out", 2).ToLowerInvariant(), 2));
        Assert.Null(codes.NameOf(expected, 3));
        Assert.Null(codes.NameOf(codes.CodeOf(string.Empty, 2), 2));
    }

    /// <summary>The default is what the existing templates use.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData(1, "X_M01")]
    [InlineData(12, "X_M12")]
    public void The_default_names_the_columns_of_the_existing_templates(int month, string expected)
        => Assert.Equal(expected, MonthColumnCodes.Default.CodeOf("X", month));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData("_M{month:00}")]
    [InlineData("{code}_M")]
    [InlineData("{code}{month}")]
    [InlineData("{code}1{month}")]
    [InlineData("{code}_M{month:0}")]
    [InlineData("{code}_{code}_{month}")]
    [InlineData("{code} {month}")]
    [InlineData("{month:00}_{code}")]
    [InlineData("1{code}_{month}")]
    public void A_pattern_that_cannot_name_a_column_is_refused(string pattern)
    {
        Assert.False(MonthColumnCodes.TryParse(pattern, out _));
        Assert.Throws<ArgumentException>(() => MonthColumnCodes.From(pattern));
    }
}
