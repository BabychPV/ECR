using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using NamedMonths = Ecr.Application.Security.NamedMonths;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>F337: the workbook of a year document has the source events of every month, each under the name of its month.</summary>
public sealed class ExcelExporterEventMonthsTests
{
    private const long Document = 1;
    private const int Version = 7;
    private const int January = 202601;

    [Fact]
    [Trait("Requirement", "F337")]
    public async Task All_months_stand_on_a_sheet_of_their_own_which_the_import_does_not_read()
    {
        using var workbook = await ExportAsync(withEvents: true);

        var months = workbook.Worksheet(EventMonthsLabels.Default.Sheet);
        var texts = months.CellsUsed().Select(c => c.GetString()).ToList();
        Assert.Equal(EventMonthsLabels.Default.Note, texts[0]);
        Assert.Equal(["2026-01", "2026-03"], texts.Where(t => t.Contains(" - 2026-", StringComparison.Ordinal)).Select(t => t[^7..]));
        Assert.Equal([1d, 3d], months.CellsUsed().Where(c => c.DataType == XLDataType.Number).Select(c => c.Value.GetNumber()));

        // The table of the period names its month as well, and it is the only one in the map.
        Assert.EndsWith(" - 2026-01", workbook.Worksheet(1).Cell(1, 1).GetString(), StringComparison.Ordinal);
        Assert.Equal([1L], ExcelExportHarness.Map(workbook).Tables.Select(b => b.TableInstanceId));
    }

    [Fact]
    [Trait("Requirement", "F337")]
    public async Task Without_source_events_the_workbook_is_as_before()
    {
        using var workbook = await ExportAsync(withEvents: false);

        Assert.DoesNotContain(workbook.Worksheets, s => s.Name == EventMonthsLabels.Default.Sheet);
        Assert.DoesNotContain("2026", workbook.Worksheet(1).Cell(1, 1).GetString(), StringComparison.Ordinal);
    }

    private static async Task<XLWorkbook> ExportAsync(bool withEvents)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var table = template.Table(template.Sheet("PLANT"), "EVENTS", TableRowMode.Dynamic, TableLayoutKind.Static);
        var volume = template.Column(table, "VOL");
        var snapshot = template.Build() with { YearLayout = true };

        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(1, Document, table.Id, Version, January)]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<long>>().ToDictionary(
                id => id, id => (IReadOnlyDictionary<string, long>)new Dictionary<string, long> { [$"E{id}"] = 100 + id }));
        var cells = Substitute.For<ICellStore>();
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<long>>().ToDictionary(
                id => id,
                id => (IReadOnlyList<CellRecord>)
                [
                    new CellRecord(new CellAddress(call.Arg<PeriodKey>(), 100 + id, volume.Id), table.Id, new CellValueData { ValueNumeric = id }),
                ]));
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        var eventTables = Substitute.For<IMonthlyEventTables>();
        eventTables.ReadAsync(Document, snapshot, 2026, Arg.Any<CancellationToken>()).Returns(
            withEvents
                ? new MonthlyEventTables(new HashSet<int> { table.Id }, [new(table.Id, January, 1, table.Id, Version), new(table.Id, 202603, 3, table.Id, Version)])
                : MonthlyEventTables.None);

        await using var file = await new ExcelExporter(
                cells, rows, metadata, Substitute.For<IStyleCatalog>(), Substitute.For<IRegistryStore>(), new StyleMapper(), new FormulaTranslator(),
                eventTables: eventTables)
            .ExportAsync(
                Document,
                new ExcelExportOptions(IncludeFormulas: false, IncludeStyles: false, Language: "en", PeriodKey: January)
                {
                    NamedMonths = NamedMonths.None with { All = true },
                },
                CancellationToken.None);
        var copy = new MemoryStream();
        await file.CopyToAsync(copy);
        copy.Position = 0;
        return new XLWorkbook(copy);
    }
}
