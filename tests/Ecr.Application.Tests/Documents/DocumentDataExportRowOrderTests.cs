using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Paging;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// A file goes out as the person sees the table (owner's rule): the rows of CSV and JSON stand in the order of the screen, like those of the workbook.
/// </summary>
public sealed class DocumentDataExportRowOrderTests
{
    private const long Document = 700;
    private const long Instance = 500;
    private const int Period = 202601;

    [Theory]
    [InlineData(DocumentExportFormat.Csv)]
    [InlineData(DocumentExportFormat.Json)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public Task A_table_whose_rows_people_add_keeps_the_order_they_were_added_in(string format)
        => SameAsOnTheScreenAsync(format, [], new() { ["R1"] = 101, ["R2"] = 102, ["R10"] = 103, ["R11"] = 104, ["R3"] = 105 }, ["R1", "R2", "R10", "R11", "R3"]);

    [Theory]
    [InlineData(DocumentExportFormat.Csv)]
    [InlineData(DocumentExportFormat.Json)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public Task Rows_of_the_template_come_first_in_its_order_and_added_rows_after_them(string format)
        => SameAsOnTheScreenAsync(
            format, [("STACK", 2), ("BOILER", 1)], new() { ["b-new"] = 7, ["STACK"] = 1, ["a-new"] = 9, ["BOILER"] = 5 }, ["BOILER", "STACK", "b-new", "a-new"]);

    private static async Task SameAsOnTheScreenAsync(
        string format, (string Key, int Ordinal)[] template, Dictionary<string, long> stored, string[] expected)
    {
        var sheet = new SheetDef(2, EcrCode.Create("Plant"), Text("Plant"), 1);
        var table = new TableDef(1, EcrCode.Create("Units"), Text("Units"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, 3);
        var name = new ColumnDef(3, EcrCode.Create("Name"), Text("Name"), 1, CellDataType.String);
        SetId(name, 11);
        table.AddColumn(name);
        var rowDefs = template.Select(r => new RowDef(3, RowKey.Create(r.Key), r.Ordinal, Text(r.Key), RowKind.Item)).ToList();
        rowDefs.ForEach(table.AddRow);
        sheet.AddTable(table);

        var rows = Substitute.For<IRowStore>();
        var cells = Substitute.For<ICellStore>();
        var metadata = Substitute.For<IMetadataCache>();
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(Instance, Document, 3, 2, Period)]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>> { [Instance] = stored });
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>> { [Instance] = [] });
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            2, 0, [sheet], new Dictionary<int, ColumnDef> { [11] = name }, rowDefs.ToDictionary(r => (3, r.RowKeyValue))));

        var file = await new DocumentDataExporter(cells, rows, metadata, Substitute.For<IRegistryStore>())
            .ExportAsync(Document, Period, format, includeFormulas: false, CancellationToken.None);

        Assert.Equal(expected, TableRowOrder.Of(stored, table).Select(r => r.RowKey));
        Assert.Equal(expected, format == DocumentExportFormat.Csv ? CsvKeys(file) : JsonKeys(file));
    }

    private static List<string> CsvKeys(byte[] file)
    {
        using var archive = new ZipArchive(new MemoryStream(file));
        using var reader = new StreamReader(Assert.Single(archive.Entries).Open(), Encoding.UTF8);
        return [.. reader.ReadToEnd().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(line => line.Split(',')[0])];
    }

    private static List<string?> JsonKeys(byte[] file)
    {
        using var document = JsonDocument.Parse(file);
        return [.. document.RootElement.GetProperty("tables")[0].GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("rowKey").GetString())];
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T entity, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
