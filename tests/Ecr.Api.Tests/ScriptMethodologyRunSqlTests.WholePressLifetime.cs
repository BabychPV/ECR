// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.WholePressLifetime.cs
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PR5 AC-7, review L 21.12 MED-2: the shared reads (<c>CalculationJobCache.SharedReadAsync</c>) live one job, not the process.
/// Configuration changed between two presses — a new methodology bound to the table (binding pairs, published versions, trace
/// flags, readers) — is seen by the second press of the same process.
/// </summary>
/// <remarks>
/// MUTATION (21.12, card): <c>SharedReadAsync</c> keeps its values in a process-wide dictionary instead of the job cache — red here
/// (the second press does not compute V4).
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Весь_документ_друге_натискання_бачить_конфіг_змінений_після_першого()
    {
        var f = await ArrangeYearAsync(2);
        var february = PressYear * 100 + 2;

        await PressWholeDocumentAsync(f, budget: 600_000);
        Assert.DoesNotContain((await CurrentResultsAsync(f))[february], line => line.StartsWith("V4|", StringComparison.Ordinal));

        var column = await AddCalculatedColumnAsync(f, $"WP4_{f.Tag}", ordinal: 64);
        await PublishScriptAsync(
            f, "W4", $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput V4: kg = row.{f.C2} * 4;", [("V4", column)]);

        await PressWholeDocumentAsync(f, budget: 600_000);

        // February: gas rows hold 2 and 4.
        Assert.Equal(
            ["V4|R1|8.0000000000000000|", "V4|R2|16.0000000000000000|"],
            (await CurrentResultsAsync(f))[february].Where(l => l.StartsWith("V4|", StringComparison.Ordinal)).Select(StripRowTagAndUnit));
    }
}
