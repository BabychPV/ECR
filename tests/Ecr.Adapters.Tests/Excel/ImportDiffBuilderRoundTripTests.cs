// tests/Ecr.Adapters.Tests/Excel/ImportDiffBuilderRoundTripTests.cs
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
/// `V-10`: прев'ю порівнює комірку книги з тим, що в ній лежало б після
/// ЕКСПОРТУ, — тому незмінена експортована книга не дає ні змін, ні відмов.
/// </summary>
/// <remarks>
/// ⚠ Наскрізний доказ (експорт → імпорт → Apply на справжньому SQL Server) —
/// <c>ImportRoundTripScenarios</c>. Тут — окремі форми даних, яких сценарій
/// через API не відтворить: порожній рядок у базі, число в колонці дати
/// (слід `V-04`), формула в обчислюваній комірці з «чужим» кешем.
/// </remarks>
public sealed class ImportDiffBuilderRoundTripTests
{
    private const long TableInstance = 500;
    private const int PeriodKeyValue = 202601;
    private const string RowKey = "R4";
    private const long RowId = 1001;

    private static readonly PeriodKey Period = new(PeriodKeyValue);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Порожній_рядок_у_базі_і_порожня_комірка_книги_не_зміна()
    {
        // ⛔ Фантом DOC-000001: «R4 C1 '' → —». У базі — `ValueString = ''`,
        // експорт пише порожню комірку, імпорт читає `null`.
        var (table, column) = Table(CellDataType.String);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");

        var diff = Build(worksheet, table, column, new CellValueData { ValueString = string.Empty });

        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Rejected);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Незмінене_число_обчислюваної_колонки_пропускається_а_змінене_відхиляється()
    {
        var (table, column) = Table(CellDataType.Formula);
        var existing = new CellValueData { ValueNumeric = 10m, IsCalculated = true };

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 1).Value = 10;

        var unchanged = Build(worksheet, table, column, existing);

        Assert.Empty(unchanged.Changes);
        Assert.Empty(unchanged.Rejected);

        // А ЗМІНЕНЕ користувачем обчислюване число — відмова, як і було.
        worksheet.Cell(2, 1).Value = 11;

        var changed = Build(worksheet, table, column, existing);

        Assert.Empty(changed.Changes);
        var rejection = Assert.Single(changed.Rejected);
        Assert.Equal("ECR-CELL-4221", rejection.ReasonCode);

        // ⛔ `V-10`: причина — ключем каталогу, а не лише українським реченням.
        Assert.Equal(ImportMessageKeys.Calculated, rejection.MessageKey);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Формула_в_обчислюваній_комірці_не_порівнюється_з_базою()
    {
        // ⚠ Excel перераховує формулу, щойно користувач змінить вхідну комірку
        // поруч, — і кешований результат розійдеться з базою. Це не правка
        // користувача: формулу туди поклав експорт.
        var (table, column) = Table(CellDataType.Formula);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 2).Value = 21;
        worksheet.Cell(2, 1).FormulaA1 = "B2*2";

        var diff = Build(worksheet, table, column, new CellValueData { ValueNumeric = 10m, IsCalculated = true });

        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Rejected);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Read_only_комірка_з_числом_не_свого_типу_не_відхиляється_на_незміненій_книзі()
    {
        // ⛔ DOC-000009, рядок RTOT: у колонці дати лежить ЧИСЛО (слід `V-04`),
        // експорт дату не пише — комірка книги порожня. Доти `Same()` бачив
        // непорожнє значення і відхиляв комірку, якої ніхто не чіпав.
        var (table, column) = Table(CellDataType.Date);
        column.SetReadOnly(true);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");

        var diff = Build(worksheet, table, column, new CellValueData { ValueNumeric = 19.75m });

        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Rejected);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Зміна_й_відмова_називають_таблицю()
    {
        // ⛔ `V-10`: у 91 таблиці шаблону ключі рядків і колонок однакові
        // (`R1`/`C1`), тож рядок переліку без таблиці не каже, де зміниться число.
        var (table, column) = Table(CellDataType.Decimal);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 1).Value = 5;

        var change = Assert.Single(Build(worksheet, table, column, new CellValueData { ValueNumeric = 4m }).Changes);

        Assert.Equal(table.Code, change.TableCode);
        Assert.NotNull(change.TableNameL10n);

        column.SetReadOnly(true);
        var rejection = Assert.Single(Build(worksheet, table, column, new CellValueData { ValueNumeric = 4m }).Rejected);

        Assert.Equal(table.Code, rejection.TableCode);
        Assert.NotNull(rejection.TableNameL10n);
        Assert.Equal(ImportMessageKeys.Calculated, rejection.MessageKey);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "Y5-08")]
    public void Y5_08_ціле_понад_int32_незміненої_книги_не_дає_фантомної_зміни_а_правка_відхиляється_в_перегляді()
    {
        // ⛔ `Int` у сховищі - `ValueNumeric decimal(34,16)`, межа int32 там не діє (5 000 000 000: літри, тенге). Доти
        // таке число читалося РЯДКОМ, а `Same` порівнює для Int лише число з числом: фантом
        // `5000000000 -> "5000000000"` на кожному імпорті. Мутація: повернути `whole is >= int.MinValue and <= int.MaxValue`
        // у умову читання - перший `Assert.Empty` червоний.
        var (table, column) = Table(CellDataType.Int);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 1).Value = 5_000_000_000d;

        var unchanged = Build(worksheet, table, column, new CellValueData { ValueNumeric = 5_000_000_000m });

        Assert.Empty(unchanged.Changes);
        Assert.Empty(unchanged.Rejected);

        worksheet.Cell(2, 1).Value = 5_000_000_001d;

        // The write refuses a number outside int32 since 2026-11-04 (`ColumnDef.ValidateValue`, item 6), so the preview does too.
        var edited = Build(worksheet, table, column, new CellValueData { ValueNumeric = 5_000_000_000m });
        Assert.Empty(edited.Changes);
        Assert.Equal(ImportMessageKeys.ExpectsInteger, Assert.Single(edited.Rejected).MessageKey);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "Z3-05")]
    [InlineData("ru-RU")]
    [InlineData("en-US")]
    [InlineData("kk-KZ")]
    public void Z3_05_дата_в_текстовій_колонці_читається_інваріантно_а_не_культурою_сервера(string culture)
    {
        // ⛔ Excel перетворює набране в текстовій колонці `1.04.2024` на DateTime, а `GetString()` форматує його
        // культурою процесу: `01.04.2024 00:00:00` (ru/kk), `4/1/2024 12:00:00 AM` (en). У базу йшов рядок, залежний від
        // машини API. Мутація: прибрати гілку `XLDataType.DateTime` - рядок залежить від культури, тест червоний.
        var (table, column) = Table(CellDataType.String);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("S0");
        worksheet.Cell(2, 1).Value = new DateTime(2024, 4, 1);
        worksheet.Cell(3, 1).Value = new DateTime(2024, 4, 1, 10, 30, 15);

        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);

            var day = Assert.Single(Build(worksheet, table, column, new CellValueData { ValueString = "x" }).Changes);
            Assert.Equal("2024-04-01", day.NewValue);

            var withTime = Assert.Single(
                BuildAt(worksheet, 3, table, column, new CellValueData { ValueString = "x" }).Changes);
            Assert.Equal("2024-04-01 10:30:15", withTime.NewValue);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    private static (TableDef Table, ColumnDef Column) Table(CellDataType type)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var column = builder.Column(table, "C1", type);
        builder.Row(table, RowKey, 1);

        return (table, column);
    }

    private static TableDiff Build(IXLWorksheet worksheet, TableDef table, ColumnDef column, CellValueData existing)
        => BuildAt(worksheet, 2, table, column, existing);

    private static TableDiff BuildAt(
        IXLWorksheet worksheet, int rowNumber, TableDef table, ColumnDef column, CellValueData existing)
        => new ImportDiffBuilder().Build(
            worksheet,
            new ExcelTableBlock(
                TableInstance, table.Id, table.Code, "S0", HeaderRow: 1,
                Columns: [new ExcelColumnRef(column.Id, column.Code, 1, false, null)],
                Rows: [new ExcelRowRef(RowKey, rowNumber)]),
            PeriodKeyValue,
            table,
            new Dictionary<CellAddress, EditDecision>(),
            new Dictionary<int, IReadOnlyDictionary<string, long>>(),
            new Dictionary<string, long>(StringComparer.Ordinal) { [RowKey] = RowId },
            new Dictionary<string, string>(StringComparer.Ordinal) { [RowKey] = "0x0A" },
            [new CellRecord(new CellAddress(Period, RowId, column.Id), table.Id, existing)]);
}
