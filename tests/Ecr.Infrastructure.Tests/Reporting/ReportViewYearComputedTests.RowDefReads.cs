using System.Xml.Linq;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// K06: the definitions of the rows a report view reads grow with its rows and not with their square. Pages do not show it: a set read again for every
/// row lies in a spool in memory. The rows are counted in the plan that ran; no time is measured.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Fact]
    [Trait("Requirement", "F161")]
    public async Task The_definitions_a_view_reads_grow_with_its_rows_and_not_with_their_square()
    {
        const int Few = 3000;
        const int Many = 14400;
        try
        {
            var few = await DefinitionsReadAsync(Few);
            var many = await DefinitionsReadAsync(Many);

            var told = string.Join("; ", few.Zip(many, (f, m) => $"{f.View}: {f.Read} for {Few} rows ({f.Steps}), {m.Read} for {Many} ({m.Steps})"));
            Assert.All(few.Concat(many), r => Assert.True(r.Read > 0, $"The plan names no step over cfg.RowDef. {told}"));

            // 4.8 times the rows: a straight line reads 4.8 times as much, the square 23 times. Half as much again is for another plan.
            Assert.True(few.Zip(many).All(p => 2 * p.Second.Read * Few <= 3 * p.First.Read * Many), $"Read more than in a straight line: {told}");
        }
        finally
        {
            // The counts set for the plans stay with the tables: the next plans in this database would be made for them.
            await ExecuteAsync(TrueCounts);
            await CleanupAsync();
        }
    }

    private const string TrueCounts = """
        DBCC UPDATEUSAGE (0, N'doc.TableRow') WITH COUNT_ROWS, NO_INFOMSGS;
        DBCC UPDATEUSAGE (0, N'cfg.RowDef') WITH COUNT_ROWS, NO_INFOMSGS;
        UPDATE STATISTICS doc.TableRow WITH FULLSCAN;
        UPDATE STATISTICS cfg.RowDef WITH FULLSCAN;
        ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
        """;

    /// <summary>What the server expects to find. After a load it still knows the time before it, and then it chooses to go through a set again for each row.</summary>
    private static readonly (string Name, string Counts)[] Expectations =
    [
        ("true counts", string.Empty),
        ("a row expected", "UPDATE STATISTICS doc.TableRow WITH ROWCOUNT = 1, PAGECOUNT = 1; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;"),
        ("a row and a definition expected", """
            UPDATE STATISTICS doc.TableRow WITH ROWCOUNT = 1, PAGECOUNT = 1;
            UPDATE STATISTICS cfg.RowDef WITH ROWCOUNT = 1, PAGECOUNT = 1;
            ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
            """),
    ];

    /// <summary>Rows of cfg.RowDef read by a report of the whole table, those taken out of a spool again included.</summary>
    private async Task<List<(string View, long Read, string Steps)>> DefinitionsReadAsync(int added)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var version = await AddNamedVersionAsync(templateId, "1", NamedRows, added);
        var doc = await NewDocumentAsync(version.VersionId, PeriodKind.Monthly);
        await NamedInstanceAsync(doc, 209905, version, [.. NamedRows.Select(r => r.Key), .. Enumerable.Range(1, added).Select(n => $"X{n}")]);
        await GenerateAsync(version.VersionId, routing: false);

        var result = new List<(string, long, string)>();
        foreach (var ((expected, counts), (kind, view)) in Expectations.SelectMany(
                     _ => new[] { ("version", $"v_{tpl}_S_T_v1"), ("stable", $"v_{tpl}_S_T") }, (e, v) => (e, v)))
        {
            await ExecuteAsync(TrueCounts + counts);
            var (plan, rows) = await PlanOfAsync($"SELECT * INTO #read FROM rpt.[{Sanitize(view)}] WHERE _DocumentId = {doc}");
            Assert.Equal(added + NamedRows.Length, rows);
            XNamespace sp = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var steps = plan.Descendants(sp + "RelOp")
                .Where(o => ((string?)o.Attribute("PhysicalOp") ?? string.Empty).Contains("Spool", StringComparison.Ordinal)
                            || o.Elements().Elements(sp + "Object").Any(x => (string?)x.Attribute("Table") == "[RowDef]"))
                .Select(o => (
                    Name: $"{o.Elements().Elements(sp + "Object").Select(x => (string?)x.Attribute("Alias")).FirstOrDefault()} {(string?)o.Attribute("PhysicalOp")}".Trim(),
                    Read: o.Elements(sp + "RunTimeInformation").Elements(sp + "RunTimeCountersPerThread")
                        .Sum(c => Math.Max((long)c.Attribute("ActualRows")!, (long?)c.Attribute("ActualRowsRead") ?? 0))))
                .ToList();
            Assert.Contains(steps, s => s.Name.StartsWith('['));
            result.Add(($"{kind}, {expected}", steps.Sum(s => s.Read), string.Join(", ", steps.Where(s => s.Read > 0).Select(s => $"{s.Name} {s.Read}"))));
        }

        return result;
    }

    /// <summary>The plan of the last statement as it ran, and the rows it put into #read.</summary>
    private async Task<(XDocument Plan, int Rows)> PlanOfAsync(string query)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 900;
        command.CommandText = $"SET STATISTICS XML ON; {query}; SET STATISTICS XML OFF; SELECT COUNT(*) AS n FROM #read;";
        await using var reader = await command.ExecuteReaderAsync();
        var plan = string.Empty;
        var rows = 0;
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.GetName(0) == "n")
                {
                    rows = reader.GetInt32(0);
                }
                else
                {
                    plan = reader.GetString(0);
                }
            }
        }
        while (await reader.NextResultAsync());
        return (XDocument.Parse(plan), rows);
    }
}
