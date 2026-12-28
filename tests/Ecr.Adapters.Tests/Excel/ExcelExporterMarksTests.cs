using System.Diagnostics;
using System.Globalization;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Documents;
using Ecr.Application.Permits.History;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// F313: the workbook shows the numbers of the page and says about them what the page says. A number typed over a formula used to go into the file as
/// the formula, so Excel showed another number and passed it on.
/// </summary>
public sealed class ExcelExporterMarksTests(ITestOutputHelper output)
{
    private const long DocumentId = 1;
    private const int Period = 202609;

    /// <summary>One row and a thousand, one table and several: the number stands in the file whatever the formula is written on.</summary>
    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(FormulaScope.Column, 1, 1)]
    [InlineData(FormulaScope.Column, 3, 1000)]
    [InlineData(FormulaScope.Cell, 2, 4)]
    [InlineData(FormulaScope.Row, 2, 4)]
    public async Task A_number_typed_over_a_formula_is_exported_as_the_number_with_a_note(FormulaScope scope, int tables, int rows)
    {
        var world = new World(scope, tables, rows, typedRow: rows);

        using var workbook = await world.ExportAsync();

        for (var table = 1; table <= tables; table++)
        {
            var sheet = workbook.Worksheet($"Sheet {table}");
            var typed = sheet.Cell(2 + rows, 2);
            Assert.False(typed.HasFormula, typed.FormulaA1);
            Assert.Equal(World.TypedNumber, typed.Value.GetNumber());
            Assert.Equal(ExportMarkTexts.Default.Typed, typed.GetComment().Text);
            if (scope == FormulaScope.Column && rows > 1)
            {
                Assert.True(sheet.Cell(3, 2).HasFormula);
                Assert.False(sheet.Cell(3, 2).HasComment);
            }
        }
    }

    /// <summary>A stored result of the formula stays a formula: it is not a number somebody typed.</summary>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task A_calculated_number_stays_a_formula_without_a_note()
    {
        using var workbook = await new World(FormulaScope.Column, 1, 3, typedRow: null).ExportAsync();

        var cells = workbook.Worksheet("Sheet 1").Range(3, 2, 5, 2).Cells().ToList();
        Assert.All(cells, c => Assert.True(c.HasFormula));
        Assert.All(cells, c => Assert.False(c.HasComment));
    }

    /// <summary>A workbook without formulas holds the numbers as before; the note says that this one is not a calculated one.</summary>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task Without_formulas_the_note_is_there_too()
    {
        using var workbook = await new World(FormulaScope.Column, 1, 2, typedRow: 2).ExportAsync(formulas: false);

        Assert.Equal(World.TypedNumber, workbook.Worksheet("Sheet 1").Cell(4, 2).Value.GetNumber());
        Assert.Equal(ExportMarkTexts.Default.Typed, workbook.Worksheet("Sheet 1").Cell(4, 2).GetComment().Text);
    }

    /// <summary>The marks are in the language of the reader; the commands are the same for a row and for a thousand of them.</summary>
    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(1, 1)]
    [InlineData(4, 1000)]
    public async Task Divided_numbers_and_late_rows_are_marked_with_the_same_number_of_commands(int tables, int rows)
    {
        var world = new World(FormulaScope.Column, tables, rows, typedRow: rows) { Marked = true };

        using var workbook = await world.ExportAsync();

        for (var table = 1; table <= tables; table++)
        {
            var sheet = workbook.Worksheet($"Sheet {table}");
            Assert.Equal(
                ["A3 [ru] divided", $"B{2 + rows} [ru] typed", $"C{2 + rows} [ru] late row"],
                sheet.CellsUsed(XLCellsUsedOptions.All).Where(c => c.HasComment).Select(c => $"{c.Address} {c.GetComment().Text}").Order(StringComparer.Ordinal));
        }

        await world.History.Received(1).PartsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await world.Rows.Received(1).GetLateRowIdsAsync(
            Arg.Is<IReadOnlyList<long>>(i => i.Count == tables), new PeriodKey(Period), LateRowsOf.Month, Arg.Any<CancellationToken>());
        Assert.Single(world.Catalog.ReceivedCalls());
    }

    /// <summary>90 tables of 100 rows, with marks and without: the time of both is in the output.</summary>
    [Fact]
    [Trait(TestCategories.Category, "Benchmark")]
    public async Task Ninety_tables_with_marks_and_without()
    {
        using (await new World(FormulaScope.Column, 1, 2, typedRow: 1).ExportAsync())
        {
        }

        var bytes = new Dictionary<bool, long>();
        foreach (var marked in new[] { false, true, false, true })
        {
            var world = new World(FormulaScope.Column, 90, 100, typedRow: 5) { Marked = marked, WithReader = marked };
            var watch = Stopwatch.StartNew();
            await using var file = await world.FileAsync();
            output.WriteLine($"marks {marked}: {watch.ElapsedMilliseconds} ms, {file.Length} bytes");
            bytes[marked] = file.Length;
        }

        // Else the two times would be of the same workbook.
        Assert.True(bytes[true] > bytes[false], $"with marks {bytes[true]} bytes, without {bytes[false]}");
    }

    private sealed class World
    {
        public const double TypedNumber = 99.5;

        private readonly int _tables;
        private readonly int _rows;
        private readonly TemplateVersionSnapshot _snapshot;
        private readonly Dictionary<long, IReadOnlyDictionary<string, long>> _rowIds = [];
        private readonly Dictionary<long, IReadOnlyList<CellRecord>> _cells = [];

        public World(FormulaScope scope, int tables, int rows, int? typedRow)
        {
            (_tables, _rows) = (tables, rows);
            var builder = new TemplateBuilder { TemplateVersionId = 7 };
            for (var t = 1; t <= tables; t++)
            {
                var sheet = builder.Sheet($"S{t}");
                sheet.Rename(new LocalizedText(new Dictionary<string, string> { ["en"] = $"Sheet {t}" }));
                var table = builder.Table(sheet, $"T{t}", layout: TableLayoutKind.PerPeriodInstance);
                var input = builder.Column(table, "A");
                var total = builder.Column(table, "TOTAL");
                var ids = new Dictionary<string, long>(StringComparer.Ordinal);
                var cells = new List<CellRecord>();
                RowDef? last = null;
                for (var r = 1; r <= rows; r++)
                {
                    last = builder.Row(table, $"R{r}", r);
                    var id = (t * 100_000L) + r;
                    ids[$"R{r}"] = id;
                    cells.Add(new CellRecord(new CellAddress(new PeriodKey(Period), id, input.Id), table.Id, new CellValueData { ValueNumeric = r }));
                    cells.Add(new CellRecord(
                        new CellAddress(new PeriodKey(Period), id, total.Id), table.Id,
                        r == typedRow
                            ? new CellValueData { ValueNumeric = (decimal)TypedNumber }
                            : new CellValueData { ValueNumeric = r * 2, IsCalculated = true }));
                }

                _ = scope == FormulaScope.Column
                    ? builder.Formula(table, "[A] * 2", column: total)
                    : builder.Formula(table, "[A] * 2", scope, scope == FormulaScope.Cell ? total : null, last);
                (_rowIds[1000 + t], _cells[1000 + t]) = (ids, cells);
            }

            _snapshot = builder.Build() with { YearLayout = true };
        }

        public bool Marked { get; init; }

        /// <summary><c>false</c> - the exporter as it was before the marks.</summary>
        public bool WithReader { get; init; } = true;

        public IRowStore Rows { get; } = Substitute.For<IRowStore>();

        public IPermitHistoryStore History { get; } = Substitute.For<IPermitHistoryStore>();

        public IUiStringCatalog Catalog { get; } = Substitute.For<IUiStringCatalog>();

        public async Task<XLWorkbook> ExportAsync(bool formulas = true)
        {
            await using var file = await FileAsync(formulas);
            var copy = new MemoryStream();
            await file.CopyToAsync(copy);
            copy.Position = 0;
            return new XLWorkbook(copy);
        }

        public async Task<Stream> FileAsync(bool formulas = true)
        {
            var tables = _snapshot.Sheets.SelectMany(s => s.Tables).ToList();
            Rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns([.. tables.Select((t, i) => new TableInstanceRef(1001 + i, DocumentId, t.Id, 7, Period))]);
            Rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(_rowIds);
            var last = "R" + _rows.ToString(CultureInfo.InvariantCulture);
            Rows.GetLateRowIdsAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), LateRowsOf.Page, Arg.Any<CancellationToken>()).Returns(new HashSet<long>());
            Rows.GetLateRowIdsAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), LateRowsOf.Month, Arg.Any<CancellationToken>())
                .Returns(Marked ? _rowIds.Values.Select(r => r[last]).ToHashSet() : []);
            History.PartsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(Marked ? [.. tables.SelectMany(t => Parts(t.Id, t.Columns[0].Id))] : []);
            Catalog.GetAsync("en", Arg.Any<CancellationToken>()).Returns(new UiStringCatalog("en", 1, new Dictionary<string, string>
            {
                ["export.mark.typedOverFormula"] = Marked ? "[ru] typed" : ExportMarkTexts.Default.Typed,
                ["export.mark.divided"] = "[ru] divided",
                ["export.mark.rowAfterApproval"] = "[ru] late row",
            }));

            var cells = Substitute.For<ICellStore>();
            cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(_cells);
            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(7, Arg.Any<CancellationToken>()).Returns(_snapshot);
            var router = Substitute.For<IMonthColumnRouter>();
            router.Enabled.Returns(true);
            router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
            var exporter = new ExcelExporter(
                cells, Rows, metadata, Substitute.For<IStyleCatalog>(), Substitute.For<IRegistryStore>(), new StyleMapper(), new FormulaTranslator(),
                marks: WithReader ? new ExportMarksReader(Rows, router, History, catalog: Catalog) : null);
            return await exporter.ExportAsync(
                DocumentId, new ExcelExportOptions(formulas, IncludeStyles: false, Language: "en", PeriodKey: Period), CancellationToken.None);
        }

        private static IEnumerable<CellPermitPart> Parts(int table, int column) =>
        [
            new(Period, DocumentId, table, null, "R1", column, 1, 5, new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 14), 0.4m),
            new(Period, DocumentId, table, null, "R1", column, 2, 6, new DateOnly(2026, 9, 15), new DateOnly(2026, 9, 30), 0.6m),
        ];
    }
}
