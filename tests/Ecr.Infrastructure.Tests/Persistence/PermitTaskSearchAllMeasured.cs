using System.Diagnostics;
using System.Reflection;
using System.Xml.Linq;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F354, a measurement, red on purpose and not to be joined: the runner shows the output of a red test only.</summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class PermitTaskSearchAllMeasured(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    [Theory]
    [InlineData(10, 200, 1)]
    [InlineData(100, 200, 1)]
    [InlineData(1_000, 100, 1)]
    [InlineData(1_000, 100, 4)]
    [InlineData(1_000, 1_000, 1)]
    public async Task Measured(int permits, int cellsOfPermit, int months)
    {
        var (registry, all) = await new PermitTaskSearchAllTests(sql, output).ArrangeAsync(permits, permits * cellsOfPermit, months);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(600);
        await db.Database.OpenConnectionAsync();
        var store = new PermitTaskStore(db);
        var report = new List<string> { $"MEASURED {permits} permits, {permits * cellsOfPermit} cells, {months} months" };
        await MeasureAsync("own question of all projects", async () => $"{(await store.ListAsync([registry], all, PermitTaskSearchAllTests.Today, PermitTaskSearchAllTests.LastEnd, false, CancellationToken.None)).Count} places");
        await MeasureAsync("for everybody", async () =>
        {
            var found = await store.SearchAllAsync([registry], PermitTaskSearchAllTests.Today, PermitTaskSearchAllTests.LastEnd, CancellationToken.None);
            return $"{found.Permits.Sum(p => p.Places.Count)} places, {found.Kinds.Count} kinds, {found.Kinds.Select(k => k.DocumentId).Distinct().Count()} documents";
        });
        await MeasureAsync("FORM bulk cells", () => RunAsync("CellsAtOnce"));
        await MeasureAsync("FORM lookup cells", () => RunAsync("CellsOfEach"));
        if (permits * cellsOfPermit > 100_000)
        {
            Assert.Fail(string.Join('\n', report));
        }

        await using var sent = store.CommandOfAll([registry], PermitTaskSearchAllTests.Today, PermitTaskSearchAllTests.LastEnd);
        report.AddRange(await PlanAsync((SqlConnection)db.Database.GetDbConnection(), sent));
        Assert.Fail(string.Join('\n', report));

        async Task<string> RunAsync(string cells)
        {
            static string Part(string name)
                => (string)typeof(PermitTaskStore).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
            await using var form = store.CommandOfAll([registry], PermitTaskSearchAllTests.Today, PermitTaskSearchAllTests.LastEnd);
            form.CommandText = form.CommandText.Replace(Part("CellsAtOnce"), Part(cells), StringComparison.Ordinal);
            var rows = 0;
            await using var reader = await form.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    rows++;
                }
            }
            while (await reader.NextResultAsync());
            return $"{rows} rows";
        }

        async Task MeasureAsync(string what, Func<Task<string>> search)
        {
            if (permits * cellsOfPermit <= 100_000)
            {
                await search();
            }

            var before = await SpentAsync();
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var clock = Stopwatch.StartNew();
            var found = await search();
            clock.Stop();
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            var after = await SpentAsync();
            report.Add($"MEASURED {what}: CPU {after.Cpu - before.Cpu} ms, {clock.ElapsedMilliseconds} ms, {after.Reads - before.Reads} pages, {allocated / 1024} KB allocated, {found}");
        }

        async Task<Spent> SpentAsync()
            => await db.Database.SqlQuery<Spent>(
                $"SELECT cpu_time AS Cpu, logical_reads AS Reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>Each statement of a millisecond or more, and its operators by their pages and processor time.</summary>
    private static async Task<List<string>> PlanAsync(SqlConnection connection, SqlCommand sent)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var lines = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 600;
        command.Parameters.AddRange([.. sent.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]);
        command.CommandText = "SET STATISTICS XML ON;\n" + sent.CommandText + "\nSET STATISTICS XML OFF;";
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount != 1 || reader.GetValue(0) is not string xml || !xml.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var statement in XDocument.Parse(xml).Descendants(ns + "StmtSimple"))
                {
                    var time = statement.Descendants(ns + "QueryTimeStats").FirstOrDefault();
                    if ((long?)time?.Attribute("CpuTime") is not > 0)
                    {
                        continue;
                    }

                    var text = string.Join(' ', ((string?)statement.Attribute("StatementText") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    lines.Add($"STATEMENT CPU {(long?)time.Attribute("CpuTime")} ms of {(long?)time.Attribute("ElapsedTime")} ms, parallel {(string?)statement.Element(ns + "QueryPlan")?.Attribute("DegreeOfParallelism")}: {text[..Math.Min(text.Length, 90)]}");
                    foreach (var step in statement.Descendants(ns + "RelOp"))
                    {
                        var threads = step.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").ToList();
                        long Of(string name) => threads.Sum(t => (long?)t.Attribute(name) ?? 0);
                        var place = step.Elements().Elements(ns + "Object").FirstOrDefault();
                        lines.Add($"  STEP {new string('.', step.Ancestors(ns + "RelOp").Count())}{(string?)step.Attribute("PhysicalOp")} {(string?)place?.Attribute("Table")}{(string?)place?.Attribute("Index")}: "
                                  + $"rows {Of("ActualRows")} (guess {(string?)step.Attribute("EstimateRows")}), runs {Of("ActualExecutions")}, pages {Of("ActualLogicalReads")}, CPU with children {Of("ActualCPUms")} ms");
                    }
                }
            }
        }
        while (await reader.NextResultAsync());
        return lines;
    }

    private sealed record Spent(int Cpu, long Reads);
}
