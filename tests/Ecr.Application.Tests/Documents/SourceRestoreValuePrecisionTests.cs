using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ D-603 (e2e AC-3, CI 50485335235): «Повернути значення з PI» бере значення з <c>ext.CellSourceValue.Value</c>
/// (<c>decimal(34,16)</c>), і прочитане число несе 16 знаків масштабу. Перевірка точності колонки рахувала хвостові нулі
/// цифрами (650 → 650.0000000000000000 = 19 цифр &gt; 18) і відхиляла повернення 422 validationBlocked.
/// </summary>
public sealed class SourceRestoreValuePrecisionTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    [InlineData("650.0000000000000000", "650")]
    [InlineData("1234567890123456.5000000000000000", "1234567890123456.5")]
    [InlineData("-1234.1250000000000000", "-1234.125")]
    public void Значення_PI_з_масштабом_сховища_вміщається_в_точність_колонки_і_не_змінюється(string stored, string expected)
    {
        var column = new ColumnDef(1, EcrCode.Create("M1"), new LocalizedText(new Dictionary<string, string> { ["en"] = "M1" }), 1, CellDataType.Decimal);
        column.SetNumericFormat(18, 2);
        var fromStore = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(column.FitsPrecision(fromStore), "передумова: сире значення сховища не вміщається (хвостові нулі)");

        var cell = PatchCellsHandler.SourceValue(fromStore);

        Assert.True(column.FitsPrecision(cell.ValueNumeric!.Value), $"{cell.ValueNumeric} не вміщається в 18 цифр");
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), cell.ValueNumeric);
        Assert.Equal(expected, cell.ValueNumeric.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(cell.IsCalculated);
    }
}
