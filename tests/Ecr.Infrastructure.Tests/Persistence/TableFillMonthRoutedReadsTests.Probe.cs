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
        ["auto", "stats before the document", "stats after the document", "100M cells left", "100M cells left, stats before", "100M cells left, stats after"];

    private const string AllStatistics =
        "UPDATE STATISTICS doc.CellValue WITH FULLSCAN; UPDATE STATISTICS doc.TableRow WITH FULLSCAN; UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;";

    private const string Loops = """
        SELECT i.TableDefId, c.ColumnDefId, c.PeriodKey AS OwnerPeriodKey, COUNT(*) AS FilledCells
          FROM doc.TableInstance AS i
         INNER LOOP JOIN doc.TableRow AS v ON v.PeriodKey = @key AND v.TableInstanceId = i.Id AND v.IsDeleted = 0
         INNER LOOP JOIN doc.TableInstance AS o
            ON o.DocumentId = @documentId AND o.TableDefId = i.TableDefId AND o.PeriodKey BETWEEN @firstOwner AND @lastOwner
           AND o.PeriodKey <> @key AND o.SheetCopyId IS NULL
         INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
            ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id AND r.RowKey = v.RowKey AND r.IsDeleted = 0
         INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (IX_CellValue_Fill (PeriodKey, TableRowId)))
            ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsCalculated = 0
         WHERE i.PeriodKey = @key AND i.DocumentId = @documentId AND i.SheetCopyId IS NULL AND i.TableDefId = @tableDefIds1
         GROUP BY i.TableDefId, c.ColumnDefId, c.PeriodKey
        OPTION (MAXDOP 1);
        """;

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
            if (i == 3)
            {
                // What the tests before this one left: about 20,000 rows of one table in some months, and few rows everywhere else.
                foreach (var month in new[] { 3, 4, 5 })
                {
                    var big = await _builder.BuildAsync(periodKey: (Year * 100) + month, columnCount: 1, rowCount: 1, rowMode: TableRowMode.Dynamic);
                    await ProbeSqlAsync(string.Create(CultureInfo.InvariantCulture, $"""
                        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                        SELECT {big.PeriodKey.Value}, NEXT VALUE FOR doc.TableRowSeq, {big.TableInstanceId}, CONCAT(N'M2_', x.n), 100 + x.n, 0, 0, SYSUTCDATETIME()
                          FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
                        """));
                }
            }

            if (state.StartsWith("100M", StringComparison.Ordinal))
            {
                await ProbeSqlAsync("UPDATE STATISTICS doc.CellValue IX_CellValue_Fill WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000;");
                await ProbeSqlAsync("DBCC UPDATEUSAGE (0, 'doc.CellValue') WITH NO_INFOMSGS; UPDATE STATISTICS doc.CellValue;");
            }

            if (state.EndsWith("before the document", StringComparison.Ordinal) || state.EndsWith("stats before", StringComparison.Ordinal))
            {
                await ProbeSqlAsync(AllStatistics);
            }

            var table = await ArrangeAsync();
            if (state.EndsWith("after the document", StringComparison.Ordinal) || state.EndsWith("stats after", StringComparison.Ordinal))
            {
                await ProbeSqlAsync(AllStatistics);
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
                var (pages, scans, plan, tables) = ProbeReplay(commands[c], commands[c].Text);
                line.Append(string.Create(CultureInfo.InvariantCulture, $" | cmd{c + 1} pages {pages} scans {scans}"));
                if (c < 2)
                {
                    continue;
                }

                line.Append(CultureInfo.InvariantCulture, $" ({tables})");
                var (loopPages, loopScans, loopPlan, loopTables) = ProbeReplay(commands[c], Loops);
                line.Append(CultureInfo.InvariantCulture, $" | LOOPS pages {loopPages} scans {loopScans} ({loopTables})");
                if (printed.Add("loops"))
                {
                    output.WriteLine($"--- LOOPS plan in #{i}\n{loopPlan}");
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
                var (forcedPages, forcedScans, forcedPlan, forcedTables) = ProbeReplay(commands[c], forced);
                line.Append(string.Create(CultureInfo.InvariantCulture, $" | FORCED pages {forcedPages} scans {forcedScans} ({forcedTables})"));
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

    private (long Pages, long Scans, string Plan, string Tables) ProbeReplay(RecordedCommand command, string text)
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
        long filled = 0;
        using (var reader = replay.ExecuteReader())
        {
            do
            {
                while (reader.Read())
                {
                    if (reader.FieldCount == 4)
                    {
                        filled += Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);
                    }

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
        return (Sum(@"logical reads\s+(\d+)"), Sum(@"Table 'CellValue'\.\s+Scan count\s+(\d+)"), plan,
            string.Create(CultureInfo.InvariantCulture, $"filled {filled}; ") + string.Join("; ", messages
                .SelectMany(m => Regex.Matches(m, @"Table '(\w+)'\.\s+Scan count\s+(\d+), logical reads\s+(\d+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
                .Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}/{m.Groups[3].Value}")));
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
