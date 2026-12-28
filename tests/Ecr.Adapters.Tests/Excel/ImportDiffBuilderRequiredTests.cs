using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// F313: the page does not empty a required cell that has a value, and a file did. The review names every such cell at once, because one of them
/// stops the whole workbook.
/// </summary>
public sealed class ImportDiffBuilderRequiredTests
{
    private const int PeriodKeyValue = 202601;

    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(1)]
    [InlineData(1000)]
    public void Every_emptied_required_cell_is_named(int rows)
    {
        var diff = Build(rows, required: true, CellDataType.Decimal, stored: true, inFile: null);

        Assert.Empty(diff.Changes);
        Assert.Equal(rows, diff.Rejected.Count);
        Assert.All(diff.Rejected, r => Assert.Equal(("ECR-CELL-0422", ImportMessageKeys.RequiredEmptied, "C1"), (r.ReasonCode, r.MessageKey, r.ColumnCode)));
        Assert.Equal(rows, diff.Rejected.Select(r => r.CellAddress).Distinct().Count());
    }

    /// <summary>An empty cell of another column still clears the value, and an empty required cell that was empty before is no change.</summary>
    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(false, CellDataType.Decimal, true, null, 1, 0)]
    [InlineData(true, CellDataType.Decimal, false, null, 0, 0)]
    [InlineData(true, CellDataType.String, true, "   ", 0, 1)]
    [InlineData(true, CellDataType.String, true, "new", 1, 0)]
    public void Only_a_value_of_a_required_column_is_kept(
        bool required, CellDataType type, bool stored, string? inFile, int changes, int rejected)
    {
        var diff = Build(1, required, type, stored, inFile);

        Assert.Equal((changes, rejected), (diff.Changes.Count, diff.Rejected.Count));
    }

    private static TableDiff Build(int rows, bool required, CellDataType type, bool stored, string? inFile)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("Water"), "Main");
        var column = builder.Column(table, "C1", type);
        column.SetRequired(required);
        var keys = Enumerable.Range(1, rows).Select(i => $"R{i}").ToList();
        keys.ForEach(k => builder.Row(table, k));

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        for (var i = 0; i < rows && inFile is not null; i++)
        {
            worksheet.Cell(2 + i, 1).Value = inFile;
        }

        var ids = keys.Select((k, i) => (k, Id: 1001L + i)).ToDictionary(x => x.k, x => x.Id, StringComparer.Ordinal);
        var value = type == CellDataType.String ? new CellValueData { ValueString = "old" } : new CellValueData { ValueNumeric = 5m };
        return new ImportDiffBuilder().Build(
            worksheet,
            new ExcelTableBlock(
                500, table.Id, table.Code, "S0", HeaderRow: 1,
                Columns: [new ExcelColumnRef(column.Id, column.Code, 1, false, null)],
                Rows: [.. keys.Select((k, i) => new ExcelRowRef(k, 2 + i))]),
            PeriodKeyValue, table, new Dictionary<CellAddress, EditDecision>(), new Dictionary<int, IReadOnlyDictionary<string, long>>(),
            ids, keys.ToDictionary(k => k, _ => "0x0A", StringComparer.Ordinal),
            stored ? [.. ids.Values.Select(id => new CellRecord(new CellAddress(new PeriodKey(PeriodKeyValue), id, column.Id), table.Id, value))] : []);
    }
}
