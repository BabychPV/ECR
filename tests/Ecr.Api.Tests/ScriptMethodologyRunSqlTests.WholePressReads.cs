// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.WholePressReads.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PR5 AC-2 / AC-7 (card integ-recalc-whole-doc-onejob): the shared reads of a whole-document press — registries, methodologies
/// (versions, imports, read tables, dependencies, trace flags, scripts, outputs, revisions), bindings and template structure — are
/// read a FIXED number of times per press: a 12-month press issues each of them as often as a 1-month press (no read per month). Counted with
/// <c>SqlClientCommandCounter</c> (every command of the process while the job runs), grouped by the first table a SELECT reads.
/// </summary>
/// <remarks>
/// <para>
/// Not counted as shared (per month by design): the month's own instances, rows, cells, results, run rows and issues; the step's
/// re-checks after parking (period states, approvals — B79 is decided per step); the document lock, the journal watermark and the
/// registry-writer barrier (a lock wait, <c>AwaitRegistryWritersAsync</c>, not a data read; each run has its own AS OF).
/// </para>
/// <para>
/// MUTATION (run 21.12, recorded in the card): <c>RecalculationJob.ExecuteAsync</c> passes <c>null</c> instead of the press cache to
/// <c>ExecuteStepAsync</c> (a job cache per month, the batching broken) — red: registries and methodologies grow with the months.
/// </para>
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    private static readonly (string Category, Regex FirstTable)[] SharedCategories =
    [
        ("registries", new Regex(@"^\[?cfg\]?\.\[?Registry", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("methodologies", new Regex(@"^\[?calc\]?\.\[?Methodology", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("bindings", new Regex(@"^\[?cfg\]?\.\[?CalculationBinding\]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("structure", new Regex(
            @"^\[?cfg\]?\.\[?(TableDef|ColumnDef|RowDef|SheetDef|Template|TemplateVersion|FormulaDef|FormulaDependency|ValidationRule)\]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Весь_документ_спільні_читання_однакові_для_1_і_12_місяців()
    {
        var one = await ArrangeYearAsync(1);
        var twelve = await ArrangeYearAsync(12);

        var pressOne = await PressWholeDocumentAsync(one, budget: 600_000, measure: true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var pressTwelve = await PressWholeDocumentAsync(twelve, budget: 600_000, measure: true);
        clock.Stop();

        Assert.Equal(1, pressOne.Claims);
        Assert.Equal(1, pressTwelve.Claims);
        Assert.Single(await CurrentResultsAsync(one));
        Assert.Equal(12, (await CurrentResultsAsync(twelve)).Count);

        var shared1 = SharedReadsOf(pressOne.Commands);
        var shared12 = SharedReadsOf(pressTwelve.Commands);
        var summary = string.Join("; ", shared12.Keys.Union(shared1.Keys).Order(StringComparer.Ordinal)
            .Select(k => $"{k}: 1 month {shared1.GetValueOrDefault(k)}, 12 months {shared12.GetValueOrDefault(k)}"));
        Assert.All(SharedCategories, c => Assert.True(shared1.ContainsKey(c.Category), "not observed: " + c.Category + " — " + summary));

        // A read per month adds 11 to its statement. The template snapshot of the process-wide metadata cache lives 5 s for a
        // draft version (MetadataCache.DraftLifetime), so a longer press may reload it once per 5 s of wall time: that, and only
        // that, is the slack. A machine so slow that the slack reaches 11 cannot tell the two apart — the test says so.
        var slack = (int)Math.Ceiling(clock.Elapsed.TotalSeconds / 5);
        Assert.True(slack < 11, $"the 12-month press took {clock.Elapsed.TotalSeconds:0} s: too slow to tell a per-month read from a cache reload");
        var perStatement1 = PerStatement(pressOne.Commands);
        var grown = PerStatement(pressTwelve.Commands)
            .Where(p => p.Value - perStatement1.GetValueOrDefault(p.Key) > slack)
            .Select(p => $"{p.Value - perStatement1.GetValueOrDefault(p.Key)} more: {p.Key}")
            .ToList();
        Assert.True(grown.Count == 0, $"shared reads grow with months (slack {slack}): {summary} | " + string.Join(" ; ", grown));
    }

    /// <summary>Shared reads by statement text.</summary>
    private static Dictionary<string, int> PerStatement(IEnumerable<string> commands)
        => commands
            .Where(t => SharedReadsOf([t]).Count > 0)
            .GroupBy(t => t, StringComparer.Ordinal)
            .ToDictionary(g => g.Key[..Math.Min(160, g.Key.Length)].ReplaceLineEndings(" ") + " #" + g.Key.Length, g => g.Count());

    /// <summary>Shared reads by category: SELECTs grouped by the first table they read.</summary>
    private static Dictionary<string, int> SharedReadsOf(IEnumerable<string> commands)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var text in commands)
        {
            // Per month by design: the registry-writer barrier of each run (a lock wait before the run's own AS OF) and the
            // month's own instances (a TableDef subquery inside a doc.TableInstance read).
            // Per wall-clock time, not per month: the process-wide metadata cache re-checks a template version's revision once per
            // window (MetadataCache, CacheLifetimes.DefaultRevision = 5 s), so a slow machine adds probes to either press.
            if (text.Contains("MAX(rd.DataRevision)", StringComparison.Ordinal)
                || text.Contains("[PresentationRevision]", StringComparison.Ordinal)
                || text.Contains("[doc].[TableInstance]", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var from = FirstFrom().Match(text);
            if (!from.Success || !text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && !text.TrimStart().StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
                && !text.TrimStart().StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var (category, table) in SharedCategories)
            {
                if (table.IsMatch(from.Groups[1].Value))
                {
                    counts[category] = counts.GetValueOrDefault(category) + 1;
                    break;
                }
            }
        }

        return counts;
    }

    [GeneratedRegex(@"\bFROM\s+([^\s(]\S*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirstFrom();
}
