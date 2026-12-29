// tests/Ecr.Application.Tests/Calculations/OutputColumnUnitsTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>Which results are converted to the unit of their column.</summary>
public sealed class OutputColumnUnitsTests
{
    private static readonly UnitCatalogSnapshot Catalog = new(
        new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
        {
            ["one"] = new(1, "one", 7, DimensionCode: "Dimensionless"),
            ["pct_vol"] = new(2, "pct_vol", 7, 0.01m, DimensionCode: "Dimensionless"),
            ["t"] = new(3, "t", 1, 1000m, DimensionCode: "Mass"),
            ["kg"] = new(4, "kg", 1, DimensionCode: "Mass"),
        },
        new Dictionary<string, int>(StringComparer.Ordinal));

    /// <summary>
    /// An output "one" of 45 is often meant as per cent already: 4500 in a column in per cent would be wrong. Only tonnes and kilograms leave no doubt.
    /// </summary>
    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(2, 1, 2)]
    [InlineData(3, 4, 4)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void A_dimensionless_result_is_not_converted(int outputUnit, int columnUnit, int storedUnit)
    {
        var units = OutputColumnUnits.Of([new OutputColumnUnit("X", 10, columnUnit)], Catalog);

        Assert.Equal(storedUnit, units?.UnitFor(10, "X", outputUnit) ?? outputUnit);
    }
}
