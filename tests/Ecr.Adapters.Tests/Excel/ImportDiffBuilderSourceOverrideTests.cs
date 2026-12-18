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
/// ✎ D-603 (крок 5): імпорт Excel у комірку, прив'язану до PI, — як у комірку формули (D-461): змінене людиною значення
/// стає ручним значенням (<c>ReplacesFormula</c> → причина «Excel import»), незмінене відносно відбитка експорту —
/// пропускається (PI оновив значення після вивантаження — це не правка людини).
/// </summary>
/// <remarks>
/// Мутація (локально): прибрати <c>ViaSourceOverride</c> з умови <c>replacesFormula</c> — червоніє перший тест
/// (зміна без <c>ReplacesFormula</c>, запис відмовив би 422 без причини).
/// </remarks>
public sealed class ImportDiffBuilderSourceOverrideTests
{
    private const long TableInstance = 500;
    private const int PeriodKeyValue = 202601;
    private const string RowKey = "7001001";
    private const long RowId = 1001;

    private static readonly PeriodKey Period = new(PeriodKeyValue);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void Змінене_значення_в_комірці_PI_стає_ручним_значенням()
    {
        var (table, month) = Table();

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 1).Value = 10;
        var block = Block(month, worksheet);
        worksheet.Cell(2, 1).Value = 15;

        var diff = Build(worksheet, block, table, month, current: 12m);

        var change = Assert.Single(diff.Changes);
        Assert.True(change.ReplacesFormula);
        Assert.Equal(15m, change.NewValue);
        Assert.Empty(diff.Rejected);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-603")]
    public void Незмінена_комірка_PI_оновлена_після_експорту_пропускається()
    {
        var (table, month) = Table();

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 1).Value = 10;
        var block = Block(month, worksheet);

        var diff = Build(worksheet, block, table, month, current: 12m);

        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Rejected);
    }

    private static (TableDef Table, ColumnDef Month) Table()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var month = builder.Column(table, "M1", CellDataType.Decimal);
        builder.Row(table, RowKey, 1);
        return (table, month);
    }

    private static TableDiff Build(IXLWorksheet worksheet, ExcelTableBlock block, TableDef table, ColumnDef month, decimal current)
    {
        var address = new CellAddress(Period, RowId, month.Id);
        var decisions = new Dictionary<CellAddress, EditDecision>
        {
            [address] = new EditDecision(true, EditDenyReason.None) { ViaFormulaOverride = true, ViaSourceOverride = true },
        };
        var existing = new[]
        {
            new CellRecord(address, table.Id, new CellValueData { ValueNumeric = current }),
        };

        return new ImportDiffBuilder().Build(
            worksheet, block, PeriodKeyValue, table,
            decisions, new Dictionary<int, IReadOnlyDictionary<string, long>>(),
            new Dictionary<string, long>(StringComparer.Ordinal) { [RowKey] = RowId },
            new Dictionary<string, string>(StringComparer.Ordinal) { [RowKey] = "0x0A" },
            existing);
    }

    private static ExcelTableBlock Block(ColumnDef month, IXLWorksheet worksheet)
    {
        IReadOnlyList<ExcelColumnRef> columns = [new ExcelColumnRef(month.Id, "M1", 1, IsCalculated: false, null)];

        return new ExcelTableBlock(
            TableInstance, TableDefId: 0, "T0", "S0", HeaderRow: 1,
            Columns: columns,
            Rows:
            [
                new ExcelRowRef(RowKey, 2, Cells: EnteredCellFingerprint.OfRow(worksheet, columns, 2)),
            ]);
    }
}
