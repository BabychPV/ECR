// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.Compilations.cs
using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>
/// F182: a worker child kept about three compiled methods more after every round of recalculations. A query whose text or shape holds an id is
/// compiled for every document, month or run, and its compiled form stays.
/// </content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const int CompilationRounds = 36;

    /// <summary>After these rounds every kind of round below was run twice.</summary>
    private const int CompilationWarmUp = 12;

    private static readonly bool[] WithAndWithoutValues = [true, false];

    /// <summary>Each round has a document of its own, a changed number, another month and new runs; the kinds of rounds repeat every six.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task A_recalculation_of_another_document_compiles_no_query_anew()
    {
        var measured = await CompilationsAsync((_, _) => Task.CompletedTask);

        Assert.True(measured.Later.Length == 0, measured.Text);
        Assert.True(measured.EntriesAtTheEnd == measured.EntriesAfterWarmUp, measured.Text);
    }

    /// <summary>The overview of the year is asked after every recalculation: the runs are new each time.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task The_numbers_of_the_year_after_new_runs_compile_no_query_anew()
    {
        var measured = await CompilationsAsync(async (harness, world) =>
        {
            foreach (var aggregate in WithAndWithoutValues)
            {
                var facts = await harness.UseAsync(s => s.GetRequiredService<ICalculationYearReader>().ReadYearAsync(
                    new CalculationYearReadRequest(
                        world.Doc.DocumentId, [Period(1), Period(2), Period(3)], [world.Instances[1], world.Instances[2]],
                        [world.InputColumns[1]], IncludeRows: !aggregate, SliceResults: !aggregate, Aggregate: aggregate),
                    CancellationToken.None));
                Assert.NotEmpty(facts.Runs);
            }
        });

        Assert.True(measured.Later.Length == 0, measured.Text);
        Assert.True(measured.EntriesAtTheEnd == measured.EntriesAfterWarmUp, measured.Text);
    }

    /// <summary>
    /// The runs come from a parameter, so the server does not know how many there are. Its plan must still look for the numbers of each
    /// (period, document, run) in the index: with a free plan a year of a large document reads the numbers of all its past runs.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task The_numbers_of_the_year_are_looked_for_by_run()
    {
        var world = await ArrangeAsync();
        await SetInputAsync(world, month: 2, 10m);
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, null);
        await harness.DrainAsync();
        foreach (var (aggregate, slice) in new[] { (true, false), (false, false), (false, true) })
        {
            var facts = await harness.UseAsync(s => s.GetRequiredService<ICalculationYearReader>().ReadYearAsync(
                new CalculationYearReadRequest(
                    world.Doc.DocumentId, [Period(1), Period(2), Period(3)], [world.Instances[1], world.Instances[2]], [], IncludeRows: false,
                    SliceResults: slice, Aggregate: aggregate),
                CancellationToken.None));
            Assert.NotEmpty(facts.Runs);
        }

        await using var db = world.Builder.CreateContext();
        var plans = await db.Database.SqlQueryRaw<PlanOf>("""
            SET NOCOUNT ON;
            -- Only the plans of this database are opened: the text of a plan of another one opens that database (Ecr.TestKit.PlanCache).
            DECLARE @own TABLE (plan_handle varbinary(64) PRIMARY KEY);
            INSERT @own
            SELECT cp.plan_handle
              FROM sys.dm_exec_cached_plans AS cp
             CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS a
             WHERE a.attribute = N'dbid' AND TRY_CONVERT(int, a.[value]) = DB_ID();

            SELECT t.[text] AS [Text], p.query_plan AS [Plan]
              FROM @own AS o
             CROSS APPLY sys.dm_exec_sql_text(o.plan_handle) AS t
             CROSS APPLY sys.dm_exec_text_query_plan(o.plan_handle, DEFAULT, DEFAULT) AS p
             WHERE t.[text] LIKE '%@k AS k%calc.CalculationResult AS r%' AND t.[text] NOT LIKE '%dm_exec_plan_attributes%'
               AND EXISTS (SELECT 1 FROM sys.dm_exec_query_stats AS s WHERE s.plan_handle = o.plan_handle)
            """).ToListAsync();
        var distinct = plans.DistinctBy(p => p.Text).ToList();
        Assert.True(distinct.Count == 5, $"{distinct.Count} texts, not 5 (keys, all numbers, numbers of a page, lines, numbers without an instance):\n{string.Join("\n---\n", distinct.Select(p => p.Text))}");
        Assert.All(distinct, p => Assert.Contains("INNER LOOP JOIN calc.CalculationResult", p.Text, StringComparison.Ordinal));
        foreach (var plan in plans)
        {
            var reads = XDocument.Parse(plan.Plan).Descendants()
                .Where(e => e.Name.LocalName == "IndexScan" && e.Elements().Any(o => o.Name.LocalName == "Object" && (string?)o.Attribute("Table") == "[CalculationResult]"))
                .ToList();
            Assert.NotEmpty(reads);
            Assert.All(reads, read =>
            {
                Assert.Equal("[IX_CalculationResult_DocRun]", (string?)read.Elements().First(o => o.Name.LocalName == "Object").Attribute("Index"));
                var sought = read.Descendants().Where(e => e.Name.LocalName == "RangeColumns").Descendants()
                    .Where(e => e.Name.LocalName == "ColumnReference").Select(e => (string?)e.Attribute("Column")).ToList();
                Assert.Contains("CalculationRunId", sought);
                Assert.Contains("PeriodKey", sought);
            });
        }
    }

    private sealed record PlanOf(string Text, string Plan);

    /// <summary>The recorder itself: a number in the text is a new query each time, a parameter is not.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task A_number_in_the_text_of_a_query_is_told_as_a_compilation()
    {
        await using var harness = NewHarness();
        using var recorder = new EfCompilationRecorder();
        for (var i = 1; i <= 4; i++)
        {
            recorder.Round = i;
#pragma warning disable EF1003 // The joined text is what this test is about; the number is its own.
            await harness.UseAsync(s => s.GetRequiredService<EcrDbContext>().Database
                .SqlQueryRaw<int>("SELECT " + (182_000 + i).ToString(CultureInfo.InvariantCulture) + " AS Value").ToListAsync());
#pragma warning restore EF1003
            await harness.UseAsync(s => s.GetRequiredService<EcrDbContext>().Database
                .SqlQueryRaw<int>("SELECT {0} AS Value", 182_000 + i).ToListAsync());
        }

        Assert.Equal([1, 2, 3, 4], recorder.Compilations.Where(c => c.Query.Contains("SELECT 182", StringComparison.Ordinal)).Select(c => c.Round));
        Assert.Equal([1], recorder.Compilations.Where(c => c.Query.Contains("SELECT {0}", StringComparison.Ordinal)).Select(c => c.Round));
    }

    private sealed record Compiled(string Later, int EntriesAfterWarmUp, int EntriesAtTheEnd, string Text);

    private async Task<Compiled> CompilationsAsync(Func<Harness, World, Task> after)
    {
        var world = await ArrangeAsync();
        await SetInputAsync(world, month: 2, 10m);
        await CloneDocumentAsync(world, CompilationRounds - 1);
        var worlds = await WorldsOfAsync(world);
        Assert.Equal(CompilationRounds, worlds.Count);

        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        using var recorder = new EfCompilationRecorder();
        var (entries, methods) = (new List<int>(), new List<int>());
        var (jobs, bodies) = (0, new List<double>());
        for (var round = 0; round < CompilationRounds; round++)
        {
            recorder.Round = round + 1;
            var own = worlds[round];
            var month = (round % 3) + 1;
            await SetInputAsync(own, month, 100m + round);
            var (before, clock) = (jobs, Stopwatch.StartNew());

            // The first run of a document, then a change of a month and its run with the passes it asks for.
            await harness.RunAsync(own, round % 2 == 0 ? null : Period(month));
            jobs += 1 + (await harness.DrainAsync()).Count;
            clock.Stop();
            await SetInputAsync(own, month, 500m + round);
            clock.Start();
            await harness.RunAsync(own, Period(month));
            jobs += 1 + (await harness.DrainAsync()).Count;
            bodies.Add(clock.Elapsed.TotalMilliseconds / (jobs - before));
            await after(harness, own);
            entries.Add(await harness.UseAsync(s => Task.FromResult(EfCompilationRecorder.CacheEntries(s.GetRequiredService<EcrDbContext>()))));
            methods.Add(recorder.DynamicMethodsSoFar);
        }

        // The changes asked for passes of the readers too, so more ran than the two jobs of each round.
        Assert.True(jobs > CompilationRounds * 2, $"only {jobs} jobs");
        var later = recorder.From(CompilationWarmUp + 1);
        var measured = bodies.Skip(CompilationWarmUp).Order().ToList();
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"Milliseconds for one job after round {CompilationWarmUp}: median {measured[measured.Count / 2]:0.0}, from {measured[0]:0.0} to {measured[^1]:0.0}\n{jobs} jobs in {CompilationRounds} rounds. Queries compiled in each round: {string.Join(' ', Enumerable.Range(1, CompilationRounds).Select(r => recorder.Compilations.Count(c => c.Round == r)))}\nEntries kept after each round: {string.Join(' ', entries)}\nMethods built at run time so far: {string.Join(' ', methods)}\nCompiled after round {CompilationWarmUp}:\n{later}");
        output.WriteLine(text);
        return new Compiled(later, entries[CompilationWarmUp - 1], entries[^1], text);
    }

    /// <summary>The document of the world and its copies, each as a world of its own.</summary>
    private static async Task<List<World>> WorldsOfAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var documents = await db.Documents.AsNoTracking().Where(d => d.ProjectId == world.Doc.ProjectId).OrderBy(d => d.Id).Select(d => d.Id).ToListAsync();
        var instances = await db.TableInstances.AsNoTracking()
            .Where(i => documents.Contains(i.DocumentId) && i.TableDefId == world.Doc.TableDefId)
            .Select(i => new { i.Id, i.DocumentId, i.PeriodKeyValue }).ToListAsync();
        var ids = instances.ConvertAll(i => i.Id);
        var rows = await db.TableRows.AsNoTracking().Where(r => ids.Contains(r.TableInstanceId)).Select(r => new { r.Id, r.TableInstanceId }).ToListAsync();
        var rowOf = rows.ToLookup(r => r.TableInstanceId, r => r.Id);
        return documents.ConvertAll(id =>
        {
            var own = instances.Where(i => i.DocumentId == id).ToDictionary(i => i.PeriodKeyValue % 100, i => i.Id);
            return world with
            {
                Doc = world.Doc with { DocumentId = id, TableInstanceId = own[1] },
                Instances = own,
                Rows = own.ToDictionary(i => i.Key, i => rowOf[i.Value].First()),
            };
        });
    }
}
