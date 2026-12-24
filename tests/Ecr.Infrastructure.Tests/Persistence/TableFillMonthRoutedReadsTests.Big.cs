using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Probe, not for merging: always red, to print its output.</summary>
public sealed partial class TableFillMonthRoutedReadsTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Probe_document_that_is_most_of_its_month()
    {
        var table = await ArrangeAsync();
        await PagesAsync(table, "@@ small document, repaired statements");
        var doc = table.Doc;
        foreach (var rows in new[] { 5000, 15000 })
        {
            await ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
                DECLARE @new TABLE (Id bigint PRIMARY KEY);
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                OUTPUT inserted.Id INTO @new
                SELECT {doc.PeriodKey.Value}, NEXT VALUE FOR doc.TableRowSeq, {doc.TableInstanceId}, CONCAT(N'B{rows}_', x.n), 100 + x.n, 0, 0, SYSUTCDATETIME()
                  FROM (SELECT TOP ({rows}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
                SELECT {doc.PeriodKey.Value}, n.Id, c.Id, {doc.TableDefId}, 3
                  FROM @new AS n CROSS JOIN (SELECT TOP (30) Id FROM cfg.ColumnDef WHERE TableDefId = {doc.TableDefId} ORDER BY Id) AS c;
                UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance;
                """));
            var recorder = new Recorder();
            await using var db = sql.CreateContext(recorder);
            await new TableFillStore(db).GetFillCountsAsync(doc.DocumentId, doc.PeriodKey, [], CancellationToken.None);
            var repaired = recorder.Commands.Last(c => c.Text.Contains("[doc].[CellValue]", StringComparison.Ordinal));
            var old = string.Create(CultureInfo.InvariantCulture, $"""
                SELECT t.TableDefId, c.ColumnDefId, COUNT(*) AS FilledCells
                FROM [doc].[TableInstance] t
                JOIN [doc].[TableRow] r ON r.PeriodKey = {doc.PeriodKey.Value} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
                JOIN [doc].[CellValue] c ON c.PeriodKey = {doc.PeriodKey.Value} AND c.TableRowId = r.Id AND c.IsCalculated = 0
                WHERE t.SheetCopyId IS NULL AND t.DocumentId = {doc.DocumentId} AND t.PeriodKey = {doc.PeriodKey.Value}
                GROUP BY t.TableDefId, c.ColumnDefId
                OPTION (RECOMPILE)
                """);
            for (var round = 1; round <= 4; round++)
            {
                await TimedAsync($"@@ +{rows} rows, round {round}, old", new RecordedCommand(old, []));
                await TimedAsync($"@@ +{rows} rows, round {round}, new", repaired);
            }
        }

        Assert.Fail("Probe: see the output.");
    }

    private async Task TimedAsync(string name, RecordedCommand command)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "SET STATISTICS IO ON; SET STATISTICS TIME ON;";
            await setup.ExecuteNonQueryAsync();
        }

        messages.Clear();
        await using var replay = connection.CreateCommand();
        replay.CommandText = command.Text;
        replay.CommandTimeout = 600;
        foreach (var (parameter, value, dbType) in command.Parameters)
        {
            replay.Parameters.Add(new SqlParameter(parameter, value ?? DBNull.Value) { DbType = dbType });
        }

        var watch = Stopwatch.StartNew();
        await replay.ExecuteNonQueryAsync();
        var all = string.Join(' ', messages);
        var io = Regex.Matches(all, @"Table '(\w+)'\.\s+Scan count\s+(\d+), logical reads\s+(\d+)", RegexOptions.None, TimeSpan.FromSeconds(5))
            .Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}/{m.Groups[3].Value}");
        var cpu = Regex.Matches(all, @"CPU time = (\d+) ms", RegexOptions.None, TimeSpan.FromSeconds(5)).Select(m => m.Groups[1].Value);
        output.WriteLine($"{name}: {string.Join(", ", io)}; cpu ms {string.Join('+', cpu)}; elapsed {watch.ElapsedMilliseconds} ms");
    }
}
