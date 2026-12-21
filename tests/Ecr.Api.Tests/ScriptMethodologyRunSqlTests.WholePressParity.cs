// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.WholePressParity.cs
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PR5 AC-1 / AC-3 (card integ-recalc-whole-doc-onejob): the whole-document press through the in-place chain (one claim, one job
/// cache for all months) gives the same results, bit for bit, as the month-per-claim press it replaced (budget 0: every month is
/// its own claim with its own cache), on two template shapes — script methodologies reading a registry, and a methodology chain
/// across sheets (a reader on a second sheet over the results of the first) plus a table alias over the month's own table. Values are compared as exact decimal text.
/// </summary>
/// <remarks>
/// Mutations tried 21.12 (card): a job cache per month instead of one per press — parity stays green (the numbers do not depend on
/// sharing the cache; the read count does, see WholePressReads); the job-cache keys of a period's instances and of a period's bounds
/// without the period (<c>ScriptCalculationModule</c>) — green too: in these templates neither reaches a value. No mutation of the
/// shared cache was found that changes a number here; the test guards the equality, not a known way to break it.
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Весь_документ_одним_claim_дає_ті_самі_числа_що_й_місяць_за_claim_скрипти_з_довідником()
    {
        var f = await ArrangeYearAsync(4);

        var perMonth = await PressWholeDocumentAsync(f, budget: 0);
        var monthResults = await CurrentResultsAsync(f);
        var whole = await PressWholeDocumentAsync(f, budget: 600_000);
        var wholeResults = await CurrentResultsAsync(f);

        Assert.Equal(4, perMonth.Claims);
        Assert.Equal(1, whole.Claims);
        Assert.Equal([PressYear * 100 + 1, PressYear * 100 + 2, PressYear * 100 + 3, PressYear * 100 + 4], wholeResults.Keys);

        // Month 4: gas rows hold 4 and 8, the three methodologies multiply by 1, 2, 3.
        Assert.Equal(
            ["V1|R1|4.0000000000000000|", "V1|R2|8.0000000000000000|", "V2|R1|8.0000000000000000|", "V2|R2|16.0000000000000000|",
             "V3|R1|12.0000000000000000|", "V3|R2|24.0000000000000000|"],
            wholeResults[PressYear * 100 + 4].Select(StripRowTagAndUnit));
        Assert.Equal(monthResults, wholeResults);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Весь_документ_одним_claim_дає_ті_самі_числа_що_й_місяць_за_claim_ланцюг_між_аркушами()
    {
        var f = await ArrangeYearAsync(3, methodologies: 0);
        var a = await PublishScriptAsync(
            f, "A", $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput Y: kg = row.{f.C2} * 2;",
            [("Y", f.OutAColumnId)]);
        await ArrangeReaderAsync(f, a);

        // A table alias over the month's own table: the month's instances come from the job cache (one per period).
        var sumColumn = await AddCalculatedColumnAsync(f, $"WS_{f.Tag}", ordinal: 70);
        await PublishScriptAsync(
            f, "S", $"rows from {f.TableCode} where row.{f.C1} == \"oil\";\ntable All = {f.TableCode};\noutput Q: kg = Sum(All.{f.C2});",
            [("Q", sumColumn)]);

        var perMonth = await PressWholeDocumentAsync(f, budget: 0);
        var monthResults = await CurrentResultsAsync(f);
        var whole = await PressWholeDocumentAsync(f, budget: 600_000);
        var wholeResults = await CurrentResultsAsync(f);

        Assert.Equal(3, perMonth.Claims);
        Assert.Equal(1, whole.Claims);

        // January: A doubles the gas inputs 10 and 5; B on the second sheet sums A's column (20 + 10).
        Assert.Contains(wholeResults[PressYear * 100 + 1], line => line.StartsWith("Z|", StringComparison.Ordinal) && line.Contains("|30.0000000000000000|", StringComparison.Ordinal));
        // March: the oil row sums the month's own inputs 3 + 6 + 9.
        Assert.Contains(wholeResults[PressYear * 100 + 3], line => line.StartsWith("Q|", StringComparison.Ordinal) && line.Contains("|18.0000000000000000|", StringComparison.Ordinal));
        Assert.Equal(monthResults, wholeResults);
    }

    /// <summary>"V1|R1_tag|4.00|unit" → "V1|R1|4.00|": the row tag and the unit id differ per fixture, not per press.</summary>
    private static string StripRowTagAndUnit(string line)
    {
        var parts = line.Split('|');
        var row = parts[1].Split('_')[0];
        return $"{parts[0]}|{row}|{parts[2]}|";
    }
}
