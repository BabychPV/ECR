using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>PROBE, not for merging: pages and plans of the fill queries under different statistics. Always red, to print its output.</summary>
public sealed partial class TableFillMonthRoutedReadsTests
{
    private static readonly string[] States =
        ["right counts", "MonthOwnerPrefetch cleanup as it is", "MonthOwnerPrefetch cleanup WITH COUNT_ROWS"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Probe_plans_under_different_statistics()
    {
        var printed = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 21; i++)
        {
            var state = States[i % States.Length];
            await ProbeSqlAsync("DBCC FREEPROCCACHE WITH NO_INFOMSGS; DBCC UPDATEUSAGE (0, 'doc.CellValue') WITH COUNT_ROWS, NO_INFOMSGS; UPDATE STATISTICS doc.CellValue;");
            if (state != States[0])
            {
                await ProbeSqlAsync("UPDATE STATISTICS doc.CellValue IX_CellValue_Fill WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000;");
                await ProbeSqlAsync(state == States[1]
                    ? "DBCC UPDATEUSAGE (0, 'doc.CellValue') WITH NO_INFOMSGS; UPDATE STATISTICS doc.CellValue;"
                    : "DBCC UPDATEUSAGE (0, 'doc.CellValue') WITH COUNT_ROWS, NO_INFOMSGS; UPDATE STATISTICS doc.CellValue;");
            }

            if (state is "stale-all" or "stale-cells" or "stale-rows")
            {
                await ProbeSqlAsync("UPDATE STATISTICS doc.CellValue WITH FULLSCAN; UPDATE STATISTICS doc.TableRow WITH FULLSCAN; UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;");
            }

            if (state == "plan-of-tiny-document")
            {
                var tiny = await _builder.BuildAsync(
                    periodKey: (Year * 100) + ViewMonth, columnCount: 1, rowCount: 1,
                    layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
                await _builder.AddPeriodInstanceAsync(tiny, new PeriodKey((Year * 100) + 1));
                _ = await ProbeCommandsAsync(tiny);
            }

            var table = await ArrangeAsync();
            switch (state)
            {
                case "full-after":
                    await ProbeSqlAsync("UPDATE STATISTICS doc.CellValue WITH FULLSCAN; UPDATE STATISTICS doc.TableRow WITH FULLSCAN; UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;");
                    break;
                case "sampled-after":
                    await ProbeSqlAsync("UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.TableInstance;");
                    break;
                case "stale-cells":
                    await ProbeSqlAsync("UPDATE STATISTICS doc.TableRow WITH FULLSCAN; UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;");
                    break;
                case "stale-rows":
                    await ProbeSqlAsync("UPDATE STATISTICS doc.CellValue WITH FULLSCAN;");
                    break;
                default:
                    break;
            }

            var commands = await ProbeCommandsAsync(table.Doc);
            var line = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"#{i} {state}:"));
            await using (var counts = new SqlConnection(sql.ConnectionString))
            {
                await counts.OpenAsync();
                await using var ask = counts.CreateCommand();
                ask.CommandText = "SELECT STRING_AGG(CONCAT(x.name, ' rows ', x.r, ' pages ', x.p), '; ') FROM (SELECT i.name, SUM(s.row_count) AS r, SUM(s.used_page_count) AS p FROM sys.dm_db_partition_stats AS s JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id WHERE s.object_id = OBJECT_ID('doc.CellValue') AND i.index_id IN (1, INDEXPROPERTY(s.object_id, 'IX_CellValue_Fill', 'IndexID')) GROUP BY i.name) AS x;";
                line.Append(" [").Append((string?)await ask.ExecuteScalarAsync()).Append(']');
            }

            for (var c = 0; c < commands.Count; c++)
            {
                var (pages, scans, plan) = ProbeReplay(commands[c], commands[c].Text);
                line.Append(string.Create(CultureInfo.InvariantCulture, $" | cmd{c + 1} {ProbeHash(commands[c].Text)} pages {pages} scans {scans}"));
                if (c < 2)
                {
                    continue;
                }

                var shape = Regex.Replace(plan, @"\d+", "", RegexOptions.None, TimeSpan.FromSeconds(5));
                if (printed.Add(ProbeHash(shape)))
                {
                    output.WriteLine($"--- plan first seen in #{i} {state}, pages {pages}\n{plan}");
                }

                var forced = Regex.Replace(
                    commands[c].Text, @"\[doc\]\.\[CellValue\] AS (\[\w+\])",
                    "$0 WITH (FORCESEEK ([IX_CellValue_Fill] ([PeriodKey], [TableRowId])))", RegexOptions.None, TimeSpan.FromSeconds(5));
                Assert.NotEqual(commands[c].Text, forced);
                var (forcedPages, forcedScans, forcedPlan) = ProbeReplay(commands[c], forced);
                line.Append(string.Create(CultureInfo.InvariantCulture, $" | FORCED pages {forcedPages} scans {forcedScans}"));
                if (printed.Add("forced" + ProbeHash(Regex.Replace(forcedPlan, @"\d+", "", RegexOptions.None, TimeSpan.FromSeconds(5)))))
                {
                    output.WriteLine($"--- FORCED plan in #{i} {state}, pages {forcedPages}\n{forcedPlan}");
                }
            }

            output.WriteLine(line.ToString());
            if (i == 0)
            {
                output.WriteLine(commands[^1].Text);
            }
        }

        Assert.Fail("Probe: see the output.");
    }

    private static string ProbeHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];

    private async Task ProbeSqlAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<RecordedCommand>> ProbeCommandsAsync(TestDocument doc)
    {
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();
        var store = new TableFillStore(db, new MonthColumnRouter(db, config), new MetadataCache(_memory, db));
        await store.GetFillCountsAsync(doc.DocumentId, doc.PeriodKey, [], CancellationToken.None);
        recorder.Commands.Clear();
        await store.GetFillCountsAsync(doc.DocumentId, doc.PeriodKey, [], CancellationToken.None);
        return [.. recorder.Commands.Where(c => c.Text.Contains("[doc].", StringComparison.Ordinal))];
    }

    private (long Pages, long Scans, string Plan) ProbeReplay(RecordedCommand command, string text)
    {
        using var connection = new SqlConnection(sql.ConnectionString);
        connection.Open();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "SET STATISTICS IO ON; SET STATISTICS XML ON;";
            setup.ExecuteNonQuery();
        }

        using var replay = connection.CreateCommand();
        replay.CommandText = text;
        replay.CommandTimeout = 600;
        foreach (var (name, value, dbType) in command.Parameters)
        {
            var p = new SqlParameter(name, value ?? DBNull.Value);
            if (value is not null)
            {
                p.DbType = dbType;
            }

            replay.Parameters.Add(p);
        }

        var plan = "";
        using (var reader = replay.ExecuteReader())
        {
            do
            {
                while (reader.Read())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string s && s.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        plan = ProbePlan(s);
                    }
                }
            }
            while (reader.NextResult());
        }

        long Sum(string pattern) => messages
            .SelectMany(m => Regex.Matches(m, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
            .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        return (Sum(@"logical reads\s+(\d+)"), Sum(@"Table 'CellValue'\.\s+Scan count\s+(\d+)"), plan);
    }

    private static string ProbePlan(string xml)
    {
        XNamespace n = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var text = new StringBuilder();
        foreach (var op in XDocument.Parse(xml).Descendants(n + "RelOp"))
        {
            bool Own(XElement e) => e.Ancestors(n + "RelOp").First() == op;
            var runs = op.Descendants(n + "RunTimeCountersPerThread").Where(Own).ToList();
            long Total(string name) => runs.Sum(r => (long?)r.Attribute(name) ?? 0);
            var target = op.Descendants(n + "Object").FirstOrDefault(Own);
            var seek = op.Descendants(n + "SeekKeys").Where(Own).Descendants(n + "ColumnReference")
                .Select(c => (string?)c.Attribute("Column")).Distinct();
            var residual = op.Descendants(n + "Predicate").Where(Own).Descendants(n + "ScalarOperator")
                .Select(s => (string?)s.Attribute("ScalarString")).FirstOrDefault(s => s is not null);
            text.Append(' ', 2 * op.Ancestors(n + "RelOp").Count())
                .Append((string?)op.Attribute("PhysicalOp")).Append(' ')
                .Append((string?)target?.Attribute("Table")).Append((string?)target?.Attribute("Index"))
                .Append(" est ").Append((string?)op.Attribute("EstimateRows"))
                .Append(" rows ").Append(Total("ActualRows")).Append(" read ").Append(Total("ActualRowsRead"))
                .Append(" exec ").Append(Total("ActualExecutions")).Append(" pages ").Append(Total("ActualLogicalReads"))
                .Append(" seek[").AppendJoin(',', seek).Append(']')
                .Append(residual is null ? "" : " residual " + residual)
                .AppendLine();
        }

        return text.ToString();
    }
}
