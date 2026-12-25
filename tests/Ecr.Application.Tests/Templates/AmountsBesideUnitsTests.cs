// tests/Ecr.Application.Tests/Templates/AmountsBesideUnitsTests.cs
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// fx-unit-check-neighbour: which sums <see cref="AmountsBesideUnits"/> names. New code, so these were never red before it; the test of
/// the publication is <see cref="PublishAmountBesideUnitWarningTests"/>.
/// </summary>
public sealed class AmountsBesideUnitsTests
{
    private const int Kilogram = 3;

    [Theory]
    [InlineData("SUM([Items].[7001001:7001002].[Amount])", 1)]
    [InlineData("1 + MAX([Items].[7001001].[Amount], 0)", 1)]
    [InlineData("SUM(CONVERT([Items].[7001001].[Amount], [Items].[7001001].[AmountUnit], 'kg'))", 0)]
    [InlineData("[Items].[7001001].[Amount] * 2", 0)]
    [InlineData("SUM([Items].[7001001:7001002].[AmountKg])", 0)]
    [InlineData("SUM([Items].[7001001:7001002].[Known])", 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-16.8")]
    public void Only_an_aggregate_over_an_amount_beside_its_unit_is_named(string expression, int expected)
    {
        var found = AmountsBesideUnits.Find(Version(expression), new RealFormulaEngine());

        Assert.Equal(expected, found.Count);
        Assert.All(found, f => Assert.Contains("Items.Amount, and the unit of each row stands in Items.AmountUnit", f, StringComparison.Ordinal));
    }

    /// <summary>Items: Amount, AmountUnit, AmountKg, then Known (in kilograms) beside another unit column.</summary>
    private static TemplateVersion Version(string expression)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Waste");

        var items = builder.Table(sheet, "Items");
        builder.Column(items, "Amount");
        builder.Column(items, "AmountUnit", CellDataType.Unit);
        builder.Column(items, "AmountKg", unitId: Kilogram);
        builder.Column(items, "Known", unitId: Kilogram);
        builder.Column(items, "OtherUnit", CellDataType.Unit);
        builder.Row(items, "7001001", 1);
        builder.Row(items, "7001002", 2);

        var totals = builder.Table(sheet, "Totals");
        var total = builder.Column(totals, "Total");
        var row = builder.Row(totals, "7009000", 1);
        builder.Formula(totals, expression, FormulaScope.Cell, total, row);

        return builder.Version();
    }
}
