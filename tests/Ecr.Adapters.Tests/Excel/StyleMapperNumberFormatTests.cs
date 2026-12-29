using System.Globalization;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// AN-70, правило людини 02.11 для експорту: <c>Scale</c> ≤ 6 — формат комірки (доповнення нулями до scale);
/// більший <c>Scale</c> (колонки Land — 16, виходи методологій — 12) — точність сховища, тож книга лишає формат
/// «Загальний» (найкоротший запис), а не «0.0000000000000000» (Excel показав би «3.0000000000000000»).
/// </summary>
public sealed class StyleMapperNumberFormatTests
{
    // ✎ 2026-12-23 (human: "calculations show full precision"): the scale only PADS zeros, it never cuts the digits
    // the cell holds - the same rule as the grid (`cellValue.ts`, `displayPaddingOf`). "0.00" showed 12.3456 as 12.35.
    [Theory]
    [InlineData(1, "0.0##############")]
    [InlineData(2, "0.00#############")]
    [InlineData(6, "0.000000#########")]
    public void Scale_up_to_six_pads_with_zeros_and_keeps_every_further_digit(byte scale, string expected)
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);

        new StyleMapper().ApplyNumberFormat(cell.Style, null, scale);

        Assert.Equal(expected, cell.Style.NumberFormat.Format);
    }

    [Fact]
    public void Scale_zero_pads_nothing_and_cuts_nothing()
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);
        cell.Value = 12.5d;

        new StyleMapper().ApplyNumberFormat(cell.Style, null, 0);

        Assert.Equal(string.Empty, cell.Style.NumberFormat.Format);
        Assert.Equal("12.5", cell.GetFormattedString(CultureInfo.InvariantCulture));
    }

    [Theory]
    // ClosedXML formats a double with all 15 decimals (12.3456 -> 12.345599999999999); real Excel keeps 15 SIGNIFICANT digits and
    // shows 12.3456 (checked in Excel itself, 23.12). 12.375 is exact in binary, so the proxy and Excel agree.
    [InlineData(2, 12.375, "12.375")]
    [InlineData(2, 12.0, "12.00")]
    [InlineData(2, 12.5, "12.50")]
    [InlineData(2, 0.30000000000000004, "0.30")]
    [InlineData(2, 1e-9, "0.000000001")]
    [InlineData(6, 3.0, "3.000000")]
    [InlineData(6, 0.1234567891, "0.1234567891")]
    public void The_cell_shows_every_digit_of_the_number_and_pads_to_scale(byte scale, double value, string shown)
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);
        cell.Value = value;

        new StyleMapper().ApplyNumberFormat(cell.Style, null, scale);

        Assert.Equal(shown, cell.GetFormattedString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void The_format_does_not_change_the_stored_number()
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);
        cell.Value = 12.3456d;

        new StyleMapper().ApplyNumberFormat(cell.Style, null, 2);

        Assert.Equal(12.3456d, cell.Value.GetNumber());
    }

    [Theory]
    [InlineData(7)]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(18)]
    public void Storage_scale_keeps_general_format_and_does_not_pad(byte scale)
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);
        cell.Value = 3m;

        new StyleMapper().ApplyNumberFormat(cell.Style, null, scale);

        Assert.Equal(string.Empty, cell.Style.NumberFormat.Format);
        Assert.Equal(0, cell.Style.NumberFormat.NumberFormatId);
        Assert.Equal("3", cell.GetFormattedString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Storage_scale_keeps_the_style_format_already_set()
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);
        cell.Style.NumberFormat.Format = "#,##0.0";

        new StyleMapper().ApplyNumberFormat(cell.Style, null, 16);

        Assert.Equal("#,##0.0", cell.Style.NumberFormat.Format);
    }

    [Fact]
    public void Display_format_wins_over_any_scale()
    {
        using var workbook = new XLWorkbook();
        var cell = workbook.AddWorksheet("S").Cell(1, 1);

        new StyleMapper().ApplyNumberFormat(cell.Style, "0.000", 16);

        Assert.Equal("0.000", cell.Style.NumberFormat.Format);
    }
}
