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
/// CNT-1 (аудит 2026-12): перегляд імпорту документа НЕ обчислює формули книги в процесі API. Формула без збереженого
/// результату (<c>&lt;f&gt;</c> без <c>&lt;v&gt;</c> — так пише програма, а не Excel) доти обчислювалася ClosedXML
/// прямо в <c>ImportDiffBuilder.Read</c> (<c>GetString()</c>): 51 тис. таких формул — хвилини CPU на запит.
/// </summary>
/// <remarks>
/// Доказ обчислення — значення, якого у файлі немає: <c>2+3</c> без результату ставало зміною «10 → 5».
/// Мутація (червоніє): у <c>ImportCellReader.Value</c> повернути <c>cell.Value</c> замість <c>CachedValue</c>.
/// </remarks>
public sealed class ImportDiffBuilderFormulaEvaluationTests
{
    private const long TableInstance = 500;
    private const int PeriodKeyValue = 202601;
    private const string RowKey = "R1";
    private const long RowId = 1001;

    private static readonly PeriodKey Period = new(PeriodKeyValue);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-1")]
    public void Формула_без_збереженого_результату_у_вхідній_комірці_не_обчислюється_а_відхиляється()
    {
        var (table, c1, c2) = Table(overridable: false);

        var diff = Build(table, c1, c2, new() { ["A2"] = ("2+3", null) }, hideC2: false);

        Assert.Empty(diff.Changes);
        var rejection = Assert.Single(diff.Rejected);
        Assert.Equal(c1.Code, rejection.ColumnCode);
        Assert.Equal("ECR-CELL-0422", rejection.ReasonCode);
        Assert.Equal(ImportMessageKeys.FormulaWithoutResult, rejection.MessageKey);
        Assert.Equal("A2", rejection.ExcelCell);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-1")]
    public void Формула_зі_збереженим_результатом_читається_збереженим_як_і_доти()
    {
        // ⚠ Межа: книга, збережена Excel, несе результат кожної формули — він і є значенням людини (обчислення дало б 100).
        var (table, c1, c2) = Table(overridable: false);

        var diff = Build(table, c1, c2, new() { ["A2"] = ("B2*100", "7") }, hideC2: false);

        Assert.Empty(diff.Rejected);
        var change = Assert.Single(diff.Changes);
        Assert.Equal(10m, change.OldValue);
        Assert.Equal(7m, change.NewValue);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-1")]
    public void Формула_системи_з_ручним_значенням_без_результату_пропускається_а_не_обчислюється()
    {
        // Наш власний експорт пише формулу D-461 у вхідну комірку без результату: це формула системи, а не значення
        // людини, — система порахує її сама. Доти ClosedXML обчислював її, і «1+1» ставало зміною «10 → 2».
        var (table, c1, c2) = Table(overridable: true);

        var diff = Build(table, c1, c2, new() { ["A2"] = ("1+1", null) }, hideC2: false);

        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Rejected);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-1")]
    public void Формула_в_прихованій_колонці_не_обчислюється_і_вважається_вписаним()
    {
        // `""` обчислюється в порожнечу: доти перегляд обчислював її й мовчав; тепер формула — вміст, відмова правами.
        var (table, c1, c2) = Table(overridable: false);

        var diff = Build(table, c1, c2, new() { ["B2"] = ("\"\"", null) }, hideC2: true);

        Assert.Empty(diff.Changes);
        var rejection = Assert.Single(diff.Rejected);
        Assert.Equal(c2.Code, rejection.ColumnCode);
        Assert.Equal("deny.NoGrant", rejection.MessageKey);
    }

    private static (TableDef Table, ColumnDef C1, ColumnDef C2) Table(bool overridable)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var c1 = builder.Column(table, "C1", CellDataType.Decimal);
        var c2 = builder.Column(table, "C2", CellDataType.Decimal);
        builder.Row(table, RowKey, 1);

        if (overridable)
        {
            var formula = builder.Formula(table, "C2 * 2", FormulaScope.Column, column: c1);
            formula.SetAllowManualOverride(true);
        }

        return (table, c1, c2);
    }

    private static TableDiff Build(
        TableDef table, ColumnDef c1, ColumnDef c2, Dictionary<string, (string, string?)> formulas, bool hideC2)
    {
        var bytes = RawFormulaWorkbook.Create(
            wb =>
            {
                var ws = wb.AddWorksheet("S0");
                ws.Cell(1, 1).Value = "C1";
                ws.Cell(1, 2).Value = "C2";
                ws.Cell(2, 1).Value = 10;
                ws.Cell(2, 2).Value = 1;
            },
            formulas);

        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var worksheet = workbook.Worksheet("S0");

        IReadOnlyList<CellRecord> current =
        [
            new CellRecord(new CellAddress(Period, RowId, c1.Id), table.Id, new CellValueData { ValueNumeric = 10m }),
            new CellRecord(new CellAddress(Period, RowId, c2.Id), table.Id, new CellValueData { ValueNumeric = 1m }),
        ];

        return new ImportDiffBuilder().Build(
            worksheet,
            new ExcelTableBlock(
                TableInstance, table.Id, table.Code, "S0", HeaderRow: 1,
                Columns:
                [
                    new ExcelColumnRef(c1.Id, c1.Code, 1, false, null),
                    new ExcelColumnRef(c2.Id, c2.Code, 2, false, null),
                ],
                Rows: [new ExcelRowRef(RowKey, 2)]),
            PeriodKeyValue,
            table,
            new Dictionary<CellAddress, EditDecision>(),
            new Dictionary<int, IReadOnlyDictionary<string, long>>(),
            new Dictionary<string, long>(StringComparer.Ordinal) { [RowKey] = RowId },
            new Dictionary<string, string>(StringComparer.Ordinal) { [RowKey] = "0x0A" },
            current,
            hideC2 ? id => id != c2.Id : null);
    }
}
