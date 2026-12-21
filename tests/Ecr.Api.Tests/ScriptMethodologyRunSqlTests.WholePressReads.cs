// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.WholePressReads.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PR5 AC-2 / AC-7 (card integ-recalc-whole-doc-onejob): the shared reads of a whole-document press — registries, methodologies
/// (versions, imports, read tables, dependencies, trace flags, scripts, outputs, revisions), bindings and template structure — are
/// read a FIXED number of times per press: a 12-month press issues no more of them than a 1-month press. Counted with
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
        var pressTwelve = await PressWholeDocumentAsync(twelve, budget: 600_000, measure: true);

        Assert.Equal(1, pressOne.Claims);
        Assert.Equal(1, pressTwelve.Claims);
        Assert.Single(await CurrentResultsAsync(one));
        Assert.Equal(12, (await CurrentResultsAsync(twelve)).Count);

        var shared1 = SharedReadsOf(pressOne.Commands);
        var shared12 = SharedReadsOf(pressTwelve.Commands);
        var summary = string.Join("; ", shared12.Keys.Union(shared1.Keys).Order(StringComparer.Ordinal)
            .Select(k => $"{k}: 1 month {shared1.GetValueOrDefault(k)}, 12 months {shared12.GetValueOrDefault(k)}"));
        Assert.All(SharedCategories, c => Assert.True(shared1.ContainsKey(c.Category), "not observed: " + c.Category + " — " + summary));
        Assert.True(
            SharedCategories.All(c => shared12.GetValueOrDefault(c.Category) <= shared1.GetValueOrDefault(c.Category)),
            "shared reads grow with months: " + summary);
    }

    /// <summary>Shared reads by category: SELECTs grouped by the first table they read.</summary>
    private static Dictionary<string, int> SharedReadsOf(IEnumerable<string> commands)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var text in commands)
        {
            // Per month by design: the registry-writer barrier of each run (a lock wait before the run's own AS OF) and the
            // month's own instances (a TableDef subquery inside a doc.TableInstance read).
            if (text.Contains("MAX(rd.DataRevision)", StringComparison.Ordinal)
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
