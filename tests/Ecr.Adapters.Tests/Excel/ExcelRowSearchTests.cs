using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// The workbook is written and compared with the rows of the template read in proportion to the formulas: the row of a formula is not searched
/// from the first row for each of them. Counted, not timed.
/// </summary>
public sealed class ExcelRowSearchTests(ITestOutputHelper output)
{
    private const long DocumentId = 1;
    private const int TemplateVersionId = 1;
    private const long InstanceId = 729;
    private static readonly PeriodKey Period = new(202609);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void The_comparison_of_a_workbook_does_not_search_the_row_of_each_formula()
    {
        var (small, large) = (Reads(50), Reads(200));
        output.WriteLine($"{small} rows read for 50 formulas, {large} for 200");

        Assert.True(small > 0, "Nothing is counted.");
        Assert.True(large <= 4 * small, $"{large} rows read for 200 formulas, {small} for 50.");

        static long Reads(int rowCount)
        {
            var (_, table, input) = Table(rowCount, "[A] + 1");
            using var workbook = new XLWorkbook();
            var sheet = workbook.Worksheets.Add("S0");
            var ids = Ids(rowCount);
            var read = CountedList.Into<RowDef>(table, "_rows");
            var diff = new ImportDiffBuilder().Build(
                sheet,
                new ExcelTableBlock(
                    InstanceId, table.Id, table.Code, "S0", HeaderRow: 1,
                    Columns: [new ExcelColumnRef(input.Id, input.Code, 1, false, null)],
                    Rows: [.. ids.Keys.Select((key, i) => new ExcelRowRef(key, i + 2))]),
                Period.Value, table,
                new Dictionary<CellAddress, EditDecision>(),
                new Dictionary<int, IReadOnlyDictionary<string, long>>(),
                ids, new Dictionary<string, string>(), []);
            Assert.Empty(diff.Changes);
            return read.Reads;
        }
    }

    /// <summary>With ranges written down at the publication as well: they are opened by the row of the formula.</summary>
    [Theory]
    [InlineData("[A] + 1", "('S'!A3+1)")]
    [InlineData("SUM([T].[R1:R3].[A])", "SUM('S'!A3:'S'!A5)")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task The_export_does_not_search_the_row_of_each_formula(string expression, string first)
    {
        var small = await Reads(50);
        var large = await Reads(200);
        output.WriteLine($"{expression}: {small} rows read for 50 formulas, {large} for 200");

        Assert.True(small > 0, "Nothing is counted.");
        Assert.True(large <= 4 * small, $"{large} rows read for 200 formulas, {small} for 50.");

        async Task<long> Reads(int rowCount)
        {
            var (builder, table, _) = Table(rowCount, expression);
            var edges = PublishChecks.Dependencies(builder.Version(), new RealFormulaEngine());

            var rows = Substitute.For<IRowStore>();
            rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns([new TableInstanceRef(InstanceId, DocumentId, table.Id, TemplateVersionId, Period.Value)]);
            rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>> { [InstanceId] = Ids(rowCount) });
            var store = Substitute.For<ICellStore>();
            store.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<long, IReadOnlyList<CellRecord>> { [InstanceId] = [] });
            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(builder.Build());
            var versions = Substitute.For<ITemplateVersionStore>();
            versions.ListFormulaDependenciesAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(edges);

            var read = CountedList.Into<RowDef>(table, "_rows");
            await using var file = await new ExcelExporter(
                store, rows, metadata, Substitute.For<IStyleCatalog>(), Substitute.For<IRegistryStore>(),
                new StyleMapper(), new FormulaTranslator(), templateVersions: versions).ExportAsync(
                DocumentId,
                new ExcelExportOptions(IncludeFormulas: true, IncludeStyles: false, Language: "en", PeriodKey: Period.Value),
                CancellationToken.None);
            var reads = read.Reads;

            using var workbook = new XLWorkbook(file);
            var written = workbook.Worksheet("S").CellsUsed(c => c.HasFormula).Select(c => c.FormulaA1).ToList();
            Assert.Equal(rowCount, written.Count);
            Assert.Equal(first, written[0]);
            return reads;
        }
    }

    private static Dictionary<string, long> Ids(int rowCount) => Enumerable.Range(1, rowCount).ToDictionary(r => $"R{r}", r => 1000L + r);

    /// <summary>One table: an input column and a column with a formula in each cell.</summary>
    private static (TemplateBuilder Builder, TableDef Table, ColumnDef Input) Table(int rowCount, string expression)
    {
        var builder = new TemplateBuilder { TemplateVersionId = TemplateVersionId };
        var table = builder.Table(builder.Sheet("S"), "T", layout: TableLayoutKind.PerPeriodInstance);
        var (input, result) = (builder.Column(table, "A"), builder.Column(table, "F"));
        for (var r = 1; r <= rowCount; r++)
        {
            builder.Formula(table, expression, FormulaScope.Cell, result, builder.Row(table, $"R{r}", r));
        }

        return (builder, table, input);
    }
}
