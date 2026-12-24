using System.Globalization;
using System.Xml.Linq;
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
    public async Task Probe_where_the_pages_of_the_cells_come_from()
    {
        var table = await ArrangeAsync();
        try
        {
            await AddNeighboursAsync(table.Doc, 1);
            await PlansAsync(table, "one");
            await AddNeighboursAsync(table.Doc, 200);
            await PlansAsync(table, "201 as they are");
            await ExecuteAsync("UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;");
            await PlansAsync(table, "201 new statistics");
            await ExecuteAsync("UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 1, PAGECOUNT = 1;");
            await PlansAsync(table, "instance 1 row");
            await ExecuteAsync("UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000;");
            await PlansAsync(table, "instance 100M");
            await ExecuteAsync("UPDATE STATISTICS doc.CellValue IX_CellValue_Fill WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000;");
            await PlansAsync(table, "cells 100M");
        }
        finally
        {
            await RemoveNeighboursAsync();
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.TableInstance");
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "doc.CellValue");
        }

        Assert.Fail("Probe: see the output.");
    }

    private async Task PlansAsync(Table table, string state)
    {
        await PagesAsync(table, "@@ " + state);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .Add(new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
            {
                InitialData = new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" },
            })
            .Build();
        var store = new TableFillStore(db, new MonthColumnRouter(db, config), new Ecr.Infrastructure.Caching.MetadataCache(_memory, db));
        await store.GetFillCountsAsync(table.Doc.DocumentId, table.Doc.PeriodKey, [], CancellationToken.None);
        foreach (var command in recorder.Commands.Where(c => c.Text.Contains("[doc].[CellValue]", StringComparison.Ordinal)))
        {
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            await using var replay = connection.CreateCommand();
            replay.CommandText = "SET STATISTICS XML ON;";
            await replay.ExecuteNonQueryAsync();
            replay.CommandText = command.Text;
            foreach (var (parameter, value, dbType) in command.Parameters)
            {
                replay.Parameters.Add(new SqlParameter(parameter, value ?? DBNull.Value) { DbType = dbType });
            }

            await using var reader = await replay.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string s && s.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        output.WriteLine($"@@ {state}, statement with {command.Parameters.Count} parameters");
                        foreach (var op in XDocument.Parse(s).Descendants().Where(e => e.Name.LocalName == "RelOp"))
                        {
                            var depth = op.Ancestors().Count(e => e.Name.LocalName == "RelOp");
                            string Sum(string name) => op.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
                                .Sum(e => (long?)e.Attribute(name) ?? 0).ToString(CultureInfo.InvariantCulture);
                            var join = op.Elements().FirstOrDefault(e => e.Name.LocalName is "NestedLoops" or "IndexScan");
                            output.WriteLine($"   {new string(' ', depth * 2)}{(string?)op.Attribute("PhysicalOp")} est {(string?)op.Attribute("EstimateRows")} "
                                + $"rows {Sum("ActualRows")} exec {Sum("ActualExecutions")} pages {Sum("ActualLogicalReads")} ahead {Sum("ActualReadAheads")} "
                                + $"{(join is null ? "" : string.Join(' ', join.Attributes().Select(a => a.Name.LocalName + "=" + a.Value)))} "
                                + (string?)op.Descendants().Where(e => e.Name.LocalName == "Object").FirstOrDefault()?.Attribute("Index"));
                        }
                    }
                }
            }
            while (await reader.NextResultAsync());
        }
    }
}
