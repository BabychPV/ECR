// tests/Ecr.Adapters.Tests/Excel/ExcelServerCultureTests.cs
using System.Globalization;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;
using static Ecr.Adapters.Tests.Excel.ExcelExportHarness;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// The customer's server may run with a decimal comma: import and export give the same numbers and texts under any culture
/// of the server process. How a typed text is read depends only on the language of the user.
/// </summary>
public sealed class ExcelServerCultureTests
{
    private static readonly string[] Servers = ["uk-UA", "ru-RU", ""];

    public static TheoryData<string, string> ServersAndUsers()
    {
        var data = new TheoryData<string, string>();
        foreach (var server in Servers)
        {
            foreach (var language in new[] { "en", "ru", "kz" })
            {
                data.Add(server, language);
            }
        }

        return data;
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [MemberData(nameof(ServersAndUsers))]
    public void Import_reads_a_number_cell_and_both_typed_texts_as_the_same_number(string server, string language)
    {
        var diff = Under(server, () => Import(
            CellDataType.Decimal,
            sheet =>
            {
                sheet.Cell(2, 1).Value = 12.5;
                sheet.Cell(2, 2).SetValue("12.5");
                sheet.Cell(2, 3).SetValue("12,5");
            },
            NumberCulture.ForLanguage(language),
            XLDataType.Number, XLDataType.Text, XLDataType.Text));

        Assert.Empty(diff.Rejected);
        Assert.Equal([12.5m, 12.5m, 12.5m], diff.Changes.Select(change => Assert.IsType<decimal>(change.NewValue)));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("uk-UA")]
    [InlineData("ru-RU")]
    public void A_time_with_a_fraction_of_a_second_in_a_text_column_is_stored_the_same(string server)
    {
        TableDiff Run() => Import(
            CellDataType.String, sheet => sheet.Cell(2, 1).Value = TimeSpan.FromSeconds(1.5), null, XLDataType.TimeSpan);

        var expected = Assert.IsType<string>(Assert.Single(Under(string.Empty, Run).Changes).NewValue);
        Assert.Contains('.', expected);

        Assert.Equal(expected, Assert.Single(Under(server, Run).Changes).NewValue);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F-06")]
    [InlineData("uk-UA")]
    [InlineData("ru-RU")]
    [InlineData("")]
    public void An_integer_column_refuses_in_the_preview_what_the_write_refuses(string server)
    {
        // Under a decimal comma the number 1.234 had the text "1,234" and was refused as ambiguous; elsewhere it passed as a change
        // and Apply refused the whole workbook (ColumnDef.ValidateValue, item 6).
        var diff = Under(server, () => Import(
            CellDataType.Int,
            sheet =>
            {
                sheet.Cell(2, 1).Value = 1.234;
                sheet.Cell(2, 2).SetValue("12,5");
                sheet.Cell(2, 3).Value = 5_000_000_000d;
                sheet.Cell(2, 4).Value = 12;
            },
            null,
            XLDataType.Number, XLDataType.Text, XLDataType.Number, XLDataType.Number));

        Assert.Equal(12, Assert.Single(diff.Changes).NewValue);
        Assert.Equal(["C1", "C2", "C3"], diff.Rejected.Select(rejection => rejection.ColumnCode));
        Assert.All(diff.Rejected, rejection => Assert.Equal(ImportMessageKeys.ExpectsInteger, rejection.MessageKey));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("uk-UA")]
    [InlineData("ru-RU")]
    public async Task Export_writes_the_same_workbook_and_import_reads_its_numbers_back(string server)
    {
        HarnessColumn[] columns = [new("N", L("Volume")), new("M", L("Mass")), new("S", L("Note"), CellDataType.String)];

        using var plain = await UnderAsync(string.Empty, () => ExportAsync(columns, []));
        using var workbook = await UnderAsync(server, () => ExportAsync(columns, []));

        Assert.Equal(Dump(plain), Dump(workbook));

        _ = Snapshot(columns, [], out var table);
        var sheet = workbook.Worksheet("Sheet");
        var diff = Under(server, () => Build(
            sheet, table, [.. table.Columns.Where(c => c.DataType == CellDataType.Decimal)],
            [.. RowKeys.Select((key, index) => new ExcelRowRef(key, 3 + index))], null));

        Assert.Empty(diff.Rejected);
        Assert.Equal(
            from row in Enumerable.Range(0, RowKeys.Length) from column in Enumerable.Range(0, 2) select Value(row, column),
            diff.Changes.Select(change => Assert.IsType<decimal>(change.NewValue)));
    }

    /// <summary>Imports row 2 of a workbook that went through a real .xlsx; one column per expected cell type.</summary>
    private static TableDiff Import(
        CellDataType type, Action<IXLWorksheet> fill, CultureInfo? user, params XLDataType[] cellTypes)
    {
        using var stream = new MemoryStream();
        using (var source = new XLWorkbook())
        {
            fill(source.Worksheets.Add("Sheet"));
            source.SaveAs(stream);
        }

        stream.Position = 0;
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheet("Sheet");
        Assert.Equal(cellTypes, cellTypes.Select((_, index) => sheet.Cell(2, index + 1).DataType));

        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("Water"), "Main");
        var columns = cellTypes.Select((_, index) => builder.Column(table, $"C{index + 1}", type)).ToList();
        builder.Row(table, "R1", 1);

        return Build(sheet, table, columns, [new ExcelRowRef("R1", 2)], user);
    }

    private static TableDiff Build(
        IXLWorksheet sheet, TableDef table, IReadOnlyList<ColumnDef> columns, IReadOnlyList<ExcelRowRef> rows, CultureInfo? user)
        => new ImportDiffBuilder().Build(
            sheet,
            new ExcelTableBlock(
                InstanceId, table.Id, table.Code, "Sheet", HeaderRow: 1,
                Columns: [.. columns.Select((column, index) => new ExcelColumnRef(column.Id, column.Code, index + 1, false, null))],
                Rows: rows),
            PeriodKeyValue,
            table,
            new Dictionary<CellAddress, EditDecision>(),
            new Dictionary<int, IReadOnlyDictionary<string, long>>(),
            rows.Select((row, index) => (row.RowKey, Id: 1001L + index)).ToDictionary(r => r.RowKey, r => r.Id, StringComparer.Ordinal),
            rows.ToDictionary(row => row.RowKey, _ => "0x0A", StringComparer.Ordinal),
            [],
            culture: user);

    private static T Under<T>(string server, Func<T> action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(server);
            return action();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, uiCulture);
        }
    }

    private static async Task<T> UnderAsync<T>(string server, Func<Task<T>> action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(server);
            return await action();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, uiCulture);
        }
    }
}
