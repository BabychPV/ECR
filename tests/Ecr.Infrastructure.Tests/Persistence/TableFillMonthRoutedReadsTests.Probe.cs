using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>PROBE, not for merging: pages and plans of the fill queries under different statistics. The first test is always red, to print its output.</summary>
public sealed partial class TableFillMonthRoutedReadsTests
{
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

    private async Task DiagnoseAsync(Table table, Run off, Run on)
    {
        output.WriteLine($"OFF {off}; ON {on}");
        var recorder = new Recorder();
        await using var watched = sql.CreateContext(recorder);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();
        var store = new TableFillStore(watched, new MonthColumnRouter(watched, config), new MetadataCache(_memory, watched));
        await store.GetFillCountsAsync(table.Doc.DocumentId, table.Doc.PeriodKey, [], CancellationToken.None);
        var foreign = recorder.Commands.Last(c => c.Text.Contains("[doc].[CellValue]", StringComparison.Ordinal));
        await FactsAsync("as found");
        Measure("as found, plan of the cache", foreign.Text, true);
        await ProbeSqlAsync("DBCC FREEPROCCACHE WITH NO_INFOMSGS;");
        Measure("as found, new plan", foreign.Text, true);
        var forced = Regex.Replace(
            foreign.Text, @"\[doc\]\.\[CellValue\] AS (\[\w+\])",
            "$0 WITH (FORCESEEK ([IX_CellValue_Fill] ([PeriodKey], [TableRowId])))", RegexOptions.None, TimeSpan.FromSeconds(5));
        Measure("as found, FORCESEEK on the cells", forced, true);
        Measure("as found, LOOPS", Loops, false);
        foreach (var repair in new[]
                 {
                     "DBCC UPDATEUSAGE (0, 'doc.CellValue') WITH COUNT_ROWS, NO_INFOMSGS;", "UPDATE STATISTICS doc.CellValue;",
                     "UPDATE STATISTICS doc.TableRow;", "UPDATE STATISTICS doc.TableInstance;",
                 })
        {
            await ProbeSqlAsync(repair);
            await ProbeSqlAsync("DBCC FREEPROCCACHE WITH NO_INFOMSGS;");
            Measure("then " + repair, foreign.Text, true);
            await FactsAsync("after " + repair);
        }

        Assert.Fail("Probe: see the output.");

        void Measure(string name, string text, bool showPlan)
        {
            var (pages, scans, plan, tables) = ProbeReplay(foreign, text);
            output.WriteLine($"@@ {name}: pages {pages}, scans {scans} ({tables})");
            if (showPlan)
            {
                output.WriteLine(plan);
            }
        }
    }

    private async Task FactsAsync(string name)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var ask = connection.CreateCommand();
        ask.CommandText = """
            SELECT CONCAT(OBJECT_NAME(s.object_id), '.', s.name, ': stats rows ', p.rows, ' changed since ', p.modification_counter, ' at ', CONVERT(varchar(19), p.last_updated, 120),
                          ' said ', (SELECT SUM(x.row_count) FROM sys.dm_db_partition_stats AS x WHERE x.object_id = s.object_id AND x.index_id = s.stats_id),
                          ' pages ', (SELECT SUM(x.used_page_count) FROM sys.dm_db_partition_stats AS x WHERE x.object_id = s.object_id AND x.index_id = s.stats_id),
                          ' now ', CONVERT(varchar(19), SYSDATETIME(), 120))
              FROM sys.stats AS s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) AS p
             WHERE s.object_id IN (OBJECT_ID('doc.CellValue'), OBJECT_ID('doc.TableRow'), OBJECT_ID('doc.TableInstance'))
             ORDER BY 1;
            """;
        output.WriteLine("@@ facts " + name);
        await using var reader = await ask.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            output.WriteLine("   " + reader.GetString(0));
        }
    }

    private async Task ProbeSqlAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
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
