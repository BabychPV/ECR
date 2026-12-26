// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.ResultReads.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>perf-report-view-own-run-join: what a view of a year layout reads to show the owner months' numbers.</summary>
public sealed partial class ReportViewYearComputedTests
{
    private const int ResultRows = 1500;

    /// <summary>More results of every run of the other projects: with a small table the server may choose to scan it all.</summary>
    private const int OtherResults = 20000;

    /// <summary>The results of a run are read once, not once for every methodology version that a binding allows. The rows stay the same.</summary>
    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public Task Results_of_a_run_are_read_once_however_many_versions_a_methodology_has()
        => ReadsStayAsync("with 40 versions of the methodology", async (_, seed) =>
        {
            await using var db = _sql.CreateContext();
            var methodologyId = await db.MethodologyVersions.Where(m => m.Id == seed.MethodologyVersionId).Select(m => m.MethodologyId).SingleAsync();
            for (var n = 2; n <= 40; n++)
            {
                db.MethodologyVersions.Add(new MethodologyVersion(methodologyId, $"{n}.0", CalculationLevel.Configuration, createdByUserId: 1, Now));
            }

            await db.SaveChangesAsync();
        });

    /// <summary>A read of one project or one document takes the results of that one only, however many other projects there are.</summary>
    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public Task Results_of_other_projects_are_not_read()
        => ReadsStayAsync("with three more, larger projects", async (v, _) =>
        {
            await AddOtherProjectsAsync(v);

            // The runs grew from 3 to 12, too few for the server to count them again by itself: with the old count it scans all results.
            // The test asks what the view reads, not how old the statistics are.
            await ExecuteAsync("UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN; UPDATE STATISTICS calc.CalculationResult WITH FULLSCAN;");
        });

    /// <summary>
    /// The same when the server still counts the runs as they were before the other projects came. A table of so few rows is not counted again by
    /// itself, and with the old count the server expects next to nothing from a run and scans the results of all documents (17 -> 508 pages).
    /// </summary>
    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    [Trait("Finding", "F189")]
    public async Task Results_of_other_projects_are_not_read_with_an_old_count_of_the_runs()
    {
        try
        {
            await ReadsStayAsync("with three more, larger projects and an old count of the runs", async (v, _) =>
            {
                await ExecuteAsync("UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN, NORECOMPUTE;");
                await AddOtherProjectsAsync(v);
                await ExecuteAsync("UPDATE STATISTICS calc.CalculationResult WITH FULLSCAN;");

                var old = (await QueryAsync("""
                    SELECT COUNT(*)
                      FROM sys.stats AS s
                     CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) AS p
                     WHERE s.object_id = OBJECT_ID(N'calc.CalculationRun') AND p.modification_counter > 0
                    """)).Single()[0];
                Assert.True((int)old! > 0, "the arrangement: the count of the runs is not old");
            });
        }
        finally
        {
            await ExecuteAsync("UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN;");
        }
    }

    /// <summary>Three more projects on the same version, each with far more results than the one that is read.</summary>
    private async Task AddOtherProjectsAsync(Version v)
    {
        for (var other = 0; other < 3; other++)
        {
            var (document, seed) = await DocumentWithResultsAsync(v);
            await ExecuteAsync($"""
                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
                SELECT cr.PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId,
                       cr.TableInstanceId, CONCAT(N'Y', n.[value]), cr.OutputCode, cr.Value, cr.UnitId, cr.Kind
                  FROM calc.CalculationResult AS cr
                 CROSS JOIN (SELECT TOP ({OtherResults}) ROW_NUMBER() OVER (ORDER BY a.object_id, a.column_id, b.object_id) AS [value]
                               FROM sys.all_columns AS a CROSS JOIN (SELECT TOP (50) object_id FROM sys.all_objects ORDER BY object_id) AS b
                              ORDER BY 1) AS n
                 WHERE cr.DocumentId = {document} AND cr.CalculationRunId IN ({seed.Run903}, {seed.Run909}) AND cr.SourceRowKey = N'R1';
                """);
        }
    }

    /// <summary>One document and its project are read, <paramref name="change"/> adds data that they don't need, and they are read again.</summary>
    private async Task ReadsStayAsync(string when, Func<Version, CalcSeed, Task> change)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var (asked, seed) = await DocumentWithResultsAsync(v);
            await GenerateAsync(v.VersionId, routing: false);
            var project = (await QueryAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {asked}")).Single()[0];
            var reads = new List<(string Name, int Months, string Query)>();
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                foreach (var (months, condition) in new[]
                         {
                             (1, $"_DocumentId = {asked} AND _PeriodKey = 209905"),
                             (12, $"_ProjectId = {project} AND _PeriodKey BETWEEN 209901 AND 209912"),
                         })
                {
                    reads.Add(($"{view.Replace(tpl, "T", StringComparison.Ordinal)}, months: {months}", months,
                        $"SELECT COUNT([K_M09]) FROM rpt.[{view}] WHERE {condition} AND [K_M09] = 90"));
                }
            }

            var before = await ResultPagesAsync(reads);
            Assert.All(before.Zip(reads), r => Assert.True(r.First.Rows == r.Second.Months * (ResultRows + 1) && r.First.Pages > 0, r.First.ToString()));
            await change(v, seed);
            AssertNoMore(before, await ResultPagesAsync(reads), when);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static void AssertNoMore(List<(string Name, int Rows, long Pages)> before, List<(string Name, int Rows, long Pages)> after, string when)
    {
        var report = $"{when}: " + string.Join("; ", before.Zip(after, (b, a) => $"{b.Name}: rows {b.Rows} -> {a.Rows}, pages of results {b.Pages} -> {a.Pages}"));
        Assert.True(before.Zip(after).All(p => p.First.Rows == p.Second.Rows && p.Second.Pages <= (p.First.Pages * 3 / 2) + 10), report);
    }

    private async Task<List<(string Name, int Rows, long Pages)>> ResultPagesAsync(List<(string Name, int Months, string Query)> reads)
    {
        var list = new List<(string, int, long)>();
        foreach (var (name, _, query) in reads)
        {
            var (rows, pages) = await PagesAsync(query, "CalculationResult");
            list.Add((name, rows, pages));
        }

        return list;
    }

    /// <summary>A document of its own project: twelve months, and a number of September for every row.</summary>
    private async Task<(long Document, CalcSeed Seed)> DocumentWithResultsAsync(Version v)
    {
        var numbers = $"SELECT TOP ({ResultRows}) ROW_NUMBER() OVER (ORDER BY o.object_id, o.column_id) + 2 AS [value] FROM sys.all_columns AS o ORDER BY 1";
        var document = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var rows = new Dictionary<int, (long Instance, long R1, long R2)>();
        for (var period = 209901; period <= 209912; period++)
        {
            rows[period] = await InstanceAsync(document, period, v.TableId);
        }

        var seed = await SeedCalcAsync(document, v, rows);
        await ExecuteAsync($"""
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT ti.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, ti.Id, CONCAT(N'X', n.[value]), n.[value], SYSUTCDATETIME()
              FROM doc.TableInstance AS ti CROSS JOIN ({numbers}) AS n
             WHERE ti.DocumentId = {document} AND ti.PeriodKey BETWEEN 209901 AND 209912;
            INSERT INTO calc.CalculationResult
                (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT cr.PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId,
                   cr.TableInstanceId, CONCAT(N'X', n.[value]), cr.OutputCode, cr.Value, cr.UnitId, cr.Kind
              FROM calc.CalculationResult AS cr CROSS JOIN ({numbers}) AS n
             WHERE cr.DocumentId = {document} AND cr.CalculationRunId IN ({seed.Run903}, {seed.Run909});
            """);
        return (document, seed);
    }
}
