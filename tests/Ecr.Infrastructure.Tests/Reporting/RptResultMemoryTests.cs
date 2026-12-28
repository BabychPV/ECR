// tests/Ecr.Infrastructure.Tests/Reporting/RptResultMemoryTests.cs
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// The memory a report of results reserves. It grouped the permits of the whole archive, so each report asked for memory for all of it and used a few
/// megabytes, and several at once would wait for each other.
/// </summary>
/// <remarks>
/// What the plan asks for is compared on every edition; what the server gives and what is used stands in the output, and says something on a full edition
/// only. The first run counts: the plan is made anew each time, so the server has not learned from the run before. Measured on Express 2025 with 780,000
/// archived rows, level 130: 1,475 MB and by permit 3,134 MB before, 21 and 23 MB now.
/// Every level the server knows is asked: which lookup gets a sort differs from one to the next.
/// Mutation: <c>05-rpt-views.sql | am.PeriodKey = cr.PeriodKey AND cr.Id &lt;&gt; 0 | am.PeriodKey = cr.PeriodKey</c> gives 157 MB.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F171")]
public sealed class RptResultMemoryTests(RptArchivedPermitCellWorld world, ITestOutputHelper output) : IClassFixture<RptArchivedPermitCellWorld>
{
    [Fact]
    public async Task A_report_of_results_asks_for_the_memory_of_its_own_rows_and_not_of_the_archive()
    {
        const int LimitKb = 40 * 1024;   // measured: 21 to 23 MB; 1,475 and 3,134 MB before
        await world.GrowAsync();
        output.WriteLine($"{await world.ServerAsync()}, {await world.RowsKeptAsync()} rows in the archive");

        var wanted = new List<string>();
        foreach (var view in new[] { "rpt.v_CalculationResult", "rpt.v_CalculationResultByPermit" })
        {
            foreach (var level in await world.LevelsAsync())
            {
                var asked = await world.MemoryAsync(view, "THOUSAND", level);
                var line = $"{view}, level {level}: {asked.Shown} rows, asks for {asked.Wanted} KB, given {asked.Granted}, used {asked.Used}";
                output.WriteLine(line);
                Assert.Equal(1000, asked.Shown);
                if (asked.Wanted > LimitKb)
                {
                    wanted.Add(line);
                }
            }
        }

        Assert.True(wanted.Count == 0, $"the limit is {LimitKb} KB: {string.Join("; ", wanted)}");
    }
}
