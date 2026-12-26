// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStateScanTests.MonthCopies.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>H04: the part of the fingerprint for the numbers of a month that are kept in the first instance of the year.</summary>
public sealed partial class DocumentSourceStateScanTests
{
    /// <summary>
    /// The part says for each month what the first instance has for it. In a yearly layout only while the month has no number of its own; with a
    /// page for each month the reader may take the number of January all the same, so there it always counts (F104).
    /// </summary>
    [Fact]
    [Trait("Finding", "H04")]
    public async Task The_part_of_a_month_changes_with_its_number_in_the_first_instance_only()
    {
        const int rows = 200;
        var document = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 0);
        var march = await InstanceAsync(document.DocumentId, document.TableDefId, Period(3), rows: 1);
        Source[] sources = [new(document.DocumentId, [document.TableDefId], [.. Enumerable.Range(1, 12).Select(Period)])];
        await ExecAsync(
            $"""
             INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT {Period(1)}, NEXT VALUE FOR doc.TableRowSeq, {document.TableInstanceId}, CONCAT(N'S', n.v), n.v, SYSUTCDATETIME()
               FROM (SELECT TOP ({rows}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS v FROM sys.all_columns) AS n
             """);
        await CellsAsync(Period(1), document.TableInstanceId, document.MonthColumnDefIds);
        var statement = DocumentSourceIssues.SourceFingerprintSql + "\n" + DocumentSourceIssues.MonthCopiesSql;
        var plain = await ReadsAsync(DocumentSourceIssues.SourceFingerprintSql, sources);
        var pages = await PartsAsync();
        Assert.Equal(12, pages.Count);
        Assert.Equal("|M:0::", pages[Period(1)]);
        Assert.All(Enumerable.Range(2, 11), m => Assert.StartsWith($"|M:{rows}:", pages[Period(m)], StringComparison.Ordinal));
        var ofPages = await ReadsAsync(statement, sources);
        Assert.True(
            ofPages - plain < (rows * 12 * 5) + 200,
            $"{ofPages - plain} pages more for {rows} rows on a page of January: {_lastReads}.");

        try
        {
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {document.TemplateVersionId}");
            var first = await PartsAsync();
            Assert.Equal(12, first.Count);
            Assert.Equal("|M:0::", first[Period(1)]);
            Assert.All(Enumerable.Range(2, 11), m => Assert.StartsWith($"|M:{rows}:", first[Period(m)], StringComparison.Ordinal));
            var reads = await ReadsAsync(statement, sources);
            Assert.True(
                reads - plain < (rows * 12 * 10) + 200,
                $"{reads - plain} pages more for {rows} rows with a number of every month in January: {_lastReads}.");

            // March changes in the instance of January: only the part of March. A number of its own: March no longer reads that one.
            var column = document.MonthColumnDefIds[2];
            await ExecAsync($"""
                UPDATE c SET ValueNumeric = 77 FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE c.PeriodKey = {Period(1)} AND r.TableInstanceId = {document.TableInstanceId} AND r.RowKey = N'S1' AND c.ColumnDefId = {column}
                """);
            var changed = await PartsAsync();
            Assert.Equal([Period(3)], changed.Where(p => p.Value != first[p.Key]).Select(p => p.Key));
            await CellsAsync(Period(3), march, [column]);
            Assert.StartsWith($"|M:{rows - 1}:", (await PartsAsync())[Period(3)], StringComparison.Ordinal);

            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {document.TemplateVersionId}");
            Assert.StartsWith($"|M:{rows}:", (await PartsAsync())[Period(3)], StringComparison.Ordinal);
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {document.TemplateVersionId}");

            // The usual source: every month has its numbers itself, the first instance only those of January.
            await ExecAsync($"DELETE doc.CellValue WHERE PeriodKey = {Period(1)} AND TableDefId = {document.TableDefId} AND ColumnDefId <> {document.MonthColumnDefIds[0]}");
            var usual = await ReadsAsync(statement, sources);
            Assert.True(usual - plain < (rows * 5) + 200, $"{usual - plain} pages more for {rows} rows without such numbers: {_lastReads}.");
        }
        finally
        {
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {document.TemplateVersionId}");
        }

        async Task<Dictionary<int, string>> PartsAsync()
            => (await ReadAsync(statement, sources))
                .Where(r => r.Value.StartsWith(DocumentSourceIssues.MonthCopiesMarker, StringComparison.Ordinal))
                .ToDictionary(r => r.Period, r => r.Value);

        Task CellsAsync(int period, long instance, IReadOnlyList<int> columns) => ExecAsync(
            $"""
             INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
             SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, r.Ordinal, 0, 0
               FROM doc.TableRow AS r JOIN cfg.ColumnDef AS c ON c.Id IN ({string.Join(", ", columns)})
              WHERE r.PeriodKey = {period} AND r.TableInstanceId = {instance}
             """);
    }

    /// <summary>A state recorded before the part existed says nothing about it; one with the part is compared whole.</summary>
    [Theory]
    [InlineData("3:9|F2:0::", "3:9|F2:0::|M:2:5:6", true)]
    [InlineData("3:9|F2:0::", "3:10|F2:0::|M:2:5:6", false)]
    [InlineData("3:9|F2:0::|M:0::", "3:9|F2:0::|M:2:5:6", false)]
    [InlineData("3:9|F2:0::|M:2:5:6", "3:9|F2:0::|M:2:5:6", true)]
    [InlineData("3:9|F2:0::", "3:9|F2:0::", true)]
    [Trait("Finding", "H04")]
    public void A_state_without_the_part_is_compared_without_it(string was, string now, bool same)
        => Assert.Equal(same, DocumentSourceIssues.SameState(was, now));
}
