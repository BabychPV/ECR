using System.IO.Compression;
using System.Text;
using System.Text.Json;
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

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F313: CSV and JSON say about the numbers what the page says: typed over a formula, divided, a row added after the approval, results out of date.
/// </summary>
public sealed class DocumentDataExportMarksTests
{
    private const long DocumentId = 700;
    private const int Period = 202601;

    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IPermitHistoryStore _history = Substitute.For<IPermitHistoryStore>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();

    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(1, 1)]
    [InlineData(3, 1000)]
    public async Task Json_marks_the_rows_and_the_columns_with_the_same_number_of_commands(int tables, int rows)
    {
        Arrange(tables, rows, marked: true);

        using var json = JsonDocument.Parse(await ExportAsync(DocumentExportFormat.Json, tellsOutOfDate: true));

        Assert.Equal(tables, json.RootElement.GetProperty("tables").GetArrayLength());
        foreach (var table in json.RootElement.GetProperty("tables").EnumerateArray())
        {
            var columns = table.GetProperty("columns").EnumerateArray().ToList();
            Assert.Equal(["RESULT"], columns.Where(c => c.TryGetProperty("outOfDate", out _)).Select(c => c.GetProperty("code").GetString()));
            var all = table.GetProperty("rows").EnumerateArray().ToList();
            var last = Assert.Single(all, r => r.TryGetProperty("addedAfterApproval", out _));
            Assert.Equal($"R{rows}", last.GetProperty("rowKey").GetString());
            Assert.Equal(["TOTAL"], Codes(Assert.Single(all, r => r.TryGetProperty("typedOverFormula", out _)), "typedOverFormula"));
            Assert.Equal(["A"], Codes(Assert.Single(all, r => r.TryGetProperty("divided", out _)), "divided"));
        }

        await _history.Received(1).PartsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await _rows.Received(1).GetLateRowIdsAsync(
            Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), LateRowsOf.Month, Arg.Any<CancellationToken>());
        await _methodologies.Received(1).GetCalculationFreshnessManyAsync(
            DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "F313")]
    public async Task Csv_has_a_file_of_notes_and_the_tables_stay_as_they_were()
    {
        Arrange(1, 2, marked: true);

        var files = Unzip(await ExportAsync(DocumentExportFormat.Csv, tellsOutOfDate: true));

        var texts = ExportMarkTexts.Default;
        Assert.Equal(
            "sheet,table,rowKey,column,note\r\n"
            + $"S1,T1,,RESULT,{texts.OutOfDate}\r\n"
            + $"S1,T1,R1,A,\"{texts.Divided}\"\r\n"
            + $"S1,T1,R2,,\"{texts.LateRow}\"\r\n"
            + $"S1,T1,R2,TOTAL,{texts.Typed}\r\n",
            files["000-notes.csv"]);
        Assert.StartsWith("rowKey,A,TOTAL,RESULT\r\nR1,1,", files["001-S1-T1.csv"], StringComparison.Ordinal);
    }

    /// <summary>A document without anything to say gives the same files as before.</summary>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task Without_marks_there_is_no_file_of_notes()
    {
        Arrange(1, 2, marked: false);

        Assert.Equal(["001-S1-T1.csv"], Unzip(await ExportAsync(DocumentExportFormat.Csv, tellsOutOfDate: true)).Keys);
    }

    /// <summary>The page tells only a reader of the whole document that its results are old: the reason can be in a sheet others don't see.</summary>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task Whoever_sees_a_part_of_the_document_is_not_told_that_results_are_old()
    {
        Arrange(1, 1, marked: true);

        var json = Encoding.UTF8.GetString(await ExportAsync(DocumentExportFormat.Json, tellsOutOfDate: false));

        Assert.DoesNotContain("outOfDate", json, StringComparison.Ordinal);
        Assert.DoesNotContain(_methodologies.ReceivedCalls(), c => c.GetMethodInfo().Name.Contains("Freshness", StringComparison.Ordinal));
    }

    private static IEnumerable<string?> Codes(JsonElement row, string name) => row.GetProperty(name).EnumerateArray().Select(c => c.GetString());

    private Task<byte[]> ExportAsync(string format, bool tellsOutOfDate)
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        return new DocumentDataExporter(
                _cells, _rows, _metadata, Substitute.For<IRegistryStore>(),
                marks: new ExportMarksReader(_rows, router, _history, methodologies: _methodologies))
            .ExportAsync(DocumentId, Period, format, false, null, null, CancellationToken.None, tellsOutOfDate: tellsOutOfDate);
    }

    private static Dictionary<string, string> Unzip(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        });
    }

    private void Arrange(int tables, int rows, bool marked)
    {
        var key = new PeriodKey(Period);
        var builder = new TemplateBuilder { TemplateVersionId = 2 };
        var instances = new List<TableInstanceRef>();
        var rowIds = new Dictionary<long, IReadOnlyDictionary<string, long>>();
        var cells = new Dictionary<long, IReadOnlyList<CellRecord>>();
        var parts = new List<CellPermitPart>();
        for (var t = 1; t <= tables; t++)
        {
            var table = builder.Table(builder.Sheet($"S{t}"), $"T{t}", TableRowMode.Dynamic, TableLayoutKind.PerPeriodInstance);
            var input = builder.Column(table, "A");
            var total = builder.Column(table, "TOTAL");
            builder.Column(table, "RESULT", CellDataType.Calculated);
            builder.Formula(table, "[A] * 2", column: total);
            instances.Add(new TableInstanceRef(500 + t, DocumentId, table.Id, 2, Period));
            var ids = Enumerable.Range(1, rows).ToDictionary(r => $"R{r}", r => (t * 100_000L) + r, StringComparer.Ordinal);
            rowIds[500 + t] = ids;
            cells[500 + t] =
            [
                .. ids.Values.Select(id => new CellRecord(new CellAddress(key, id, input.Id), table.Id, new CellValueData { ValueNumeric = 1m })),
                .. ids.Values.Select(id => new CellRecord(
                    new CellAddress(key, id, total.Id), table.Id,
                    new CellValueData { ValueNumeric = 2m, IsCalculated = !marked || id != ids[$"R{rows}"] })),
            ];
            parts.Add(new CellPermitPart(
                Period, DocumentId, table.Id, null, "R1", input.Id, 1, 5, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), 0.4m));
            parts.Add(new CellPermitPart(
                Period, DocumentId, table.Id, null, "R1", input.Id, 2, 6, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), 0.6m));
        }

        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(instances);
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(rowIds);
        _rows.GetLateRowIdsAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), LateRowsOf.Month, Arg.Any<CancellationToken>())
            .Returns(marked ? rowIds.Values.Select(r => r[$"R{rows}"]).ToHashSet() : []);
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), key, Arg.Any<CancellationToken>()).Returns(cells);
        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(builder.Build() with { YearLayout = true });
        _history.PartsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(marked ? parts : []);
        var at = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        _methodologies.GetCalculationFreshnessManyAsync(
                DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, CalculationFreshness> { [Period] = new(at, marked ? at.AddHours(1) : null) });
    }
}
