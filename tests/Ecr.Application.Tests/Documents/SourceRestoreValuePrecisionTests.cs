using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ D-603 (e2e AC-3, CI 50485335235): "Restore value from PI" takes the value from <c>ext.CellSourceValue.Value</c>
/// (<c>decimal(34,16)</c>), and the number read carries 16 digits of scale. The column precision check counted trailing zeros
/// as digits (650 → 650.0000000000000000 = 19 digits &gt; 18) and rejected the restore with 422 validationBlocked.
/// </summary>
public sealed class SourceRestoreValuePrecisionTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    [InlineData("650.0000000000000000", "650")]
    [InlineData("1234567890123456.5000000000000000", "1234567890123456.5")]
    [InlineData("-1234.1250000000000000", "-1234.125")]
    public void A_PI_value_with_storage_scale_fits_the_column_precision_and_is_unchanged(string stored, string expected)
    {
        var column = new ColumnDef(1, EcrCode.Create("M1"), new LocalizedText(new Dictionary<string, string> { ["en"] = "M1" }), 1, CellDataType.Decimal);
        column.SetNumericFormat(18, 2);
        var fromStore = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(column.FitsPrecision(fromStore), "precondition: the raw storage value does not fit (trailing zeros)");

        var cell = PatchCellsHandler.SourceValue(fromStore);

        Assert.True(column.FitsPrecision(cell.ValueNumeric!.Value), $"{cell.ValueNumeric} does not fit 18 digits");
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), cell.ValueNumeric);
        Assert.Equal(expected, cell.ValueNumeric.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(cell.IsCalculated);
    }
}
