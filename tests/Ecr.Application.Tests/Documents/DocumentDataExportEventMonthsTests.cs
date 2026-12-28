using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using NamedMonths = Ecr.Application.Security.NamedMonths;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F337: the file of a year document has the source events of every month and says which month a row is of. It is made for one period, and the
/// events of the others used to be left out without a word.
/// </summary>
public sealed class DocumentDataExportEventMonthsTests
{
    private const long Document = 710;
    private const int Version = 5;
    private const int January = 202601;
    private const int March = 202603;

    [Fact]
    [Trait("Requirement", "F337")]
    public async Task Csv_has_the_months_of_one_table_in_one_file_with_the_month_in_every_row()
    {
        using var archive = new ZipArchive(new MemoryStream(await ExportAsync(DocumentExportFormat.Csv, All)));

        Assert.Equal(
            ["001-PLANT-EVENTS.csv: period,rowKey,VOL|2026-01,E1,1|2026-03,E3,3", "002-PLANT-MANUAL.csv: rowKey,VOL|H1,7"],
            archive.Entries.Select(e =>
            {
                using var reader = new StreamReader(e.Open(), Encoding.UTF8);
                return $"{e.FullName}: {string.Join('|', reader.ReadToEnd().Split("\r\n", StringSplitOptions.RemoveEmptyEntries))}";
            }));
    }

    [Fact]
    [Trait("Requirement", "F337")]
    public async Task Json_has_an_object_for_every_month()
        => Assert.Equal(["EVENTS 202601 E1", "EVENTS 202603 E3", "MANUAL - H1"], await JsonAsync(All));

    /// <summary>A month its reader may not see is not in the file.</summary>
    [Fact]
    [Trait("Requirement", "F337")]
    public async Task A_month_closed_to_the_reader_is_left_out()
        => Assert.Equal(["EVENTS 202601 E1", "MANUAL - H1"], await JsonAsync(NamedMonths.None));

    private static NamedMonths All => NamedMonths.None with { All = true };

    private static async Task<List<string>> JsonAsync(NamedMonths months)
    {
        using var json = JsonDocument.Parse(await ExportAsync(DocumentExportFormat.Json, months));
        return
        [
            .. json.RootElement.GetProperty("tables").EnumerateArray().Select(t =>
                $"{t.GetProperty("table").GetString()} {(t.TryGetProperty("periodKey", out var month) ? month.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")} "
                + string.Join(',', t.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("rowKey").GetString()))),
        ];
    }

    private static async Task<byte[]> ExportAsync(string format, NamedMonths months)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = template.Sheet("PLANT");
        var events = template.Table(sheet, "EVENTS", TableRowMode.Dynamic, TableLayoutKind.Static);
        var volume = template.Column(events, "VOL");
        var manual = template.Table(sheet, "MANUAL", TableRowMode.Dynamic, TableLayoutKind.Static);
        var typed = template.Column(manual, "VOL");
        var snapshot = template.Build() with { YearLayout = true };

        // Instance: month, row, value.
        var stored = new Dictionary<long, (int Period, string Row, int Column, int Table, decimal Value)>
        {
            [1] = (January, "E1", volume.Id, events.Id, 1m), [2] = (January, "H1", typed.Id, manual.Id, 7m), [3] = (March, "E3", volume.Id, events.Id, 3m),
        };
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(1, Document, events.Id, Version, January), new TableInstanceRef(2, Document, manual.Id, Version, January)]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => stored.Where(s => call.Arg<IReadOnlyList<long>>().Contains(s.Key) && s.Value.Period == call.Arg<PeriodKey>().Value)
                .ToDictionary(s => s.Key, s => (IReadOnlyDictionary<string, long>)new Dictionary<string, long> { [s.Value.Row] = 100 + s.Key }));
        var cells = Substitute.For<ICellStore>();
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => stored.Where(s => call.Arg<IReadOnlyList<long>>().Contains(s.Key) && s.Value.Period == call.Arg<PeriodKey>().Value)
                .ToDictionary(s => s.Key, s => (IReadOnlyList<CellRecord>)
                [
                    new CellRecord(new CellAddress(new PeriodKey(s.Value.Period), 100 + s.Key, s.Value.Column), s.Value.Table, new CellValueData { ValueNumeric = s.Value.Value }),
                ]));
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        var eventTables = Substitute.For<IMonthlyEventTables>();
        eventTables.ReadAsync(Document, snapshot, 2026, Arg.Any<CancellationToken>()).Returns(new MonthlyEventTables(
            new HashSet<int> { events.Id },
            [new(events.Id, January, 1, events.Id, Version), new(events.Id, 202602, 9, events.Id, Version), new(events.Id, March, 3, events.Id, Version)]));

        return await new DocumentDataExporter(cells, rows, metadata, Substitute.For<IRegistryStore>(), eventTables: eventTables)
            .ExportAsync(Document, January, format, includeFormulas: false, null, null, CancellationToken.None, namedMonths: months);
    }
}
