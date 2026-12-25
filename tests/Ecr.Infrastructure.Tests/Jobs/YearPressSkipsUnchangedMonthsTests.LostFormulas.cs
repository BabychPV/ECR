// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.LostFormulas.cs
using System.Text.Json;
using Ecr.Application.Recalculation;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-missed-month-looks-current: a recalculation of the year puts a job of formulas in the queue, and that job fails for good.</summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// April is out of date after the failure. The year is recalculated once more, through the real queue: it does not leave April out as a month
    /// without a change, and nothing stays out of date.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task The_next_recalculation_of_the_year_takes_the_marks_of_a_failed_formula_job_away()
    {
        var (builder, document) = await ArrangeAsync();
        var read = await ComputedColumnAsync(document);
        await ReadsAsync(document, read, kind: 3, offset: -1);
        Assert.Equal(Months, (await PressAsync(builder, document, screen: 202601, Press, full: true)).Steps);
        Assert.Empty(await OutOfDateAsync(document));

        using (var memory = new MemoryCache(new MemoryCacheOptions()))
        {
            await using var db = Sql.CreateContext();
            var marks = new ReaderMonthMarks(db, new TestClock(Press.AddMinutes(10)), metadata: new MetadataCache(memory, db));
            await new FailedFormulaJobMarks(db, marks).OnNotDoneAsync(
                "failed",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(
                    0, 202604, [new DirtyCell(0, read, document.TableDefId, 3, PeriodKey: 202604)], document.DocumentId)),
                CancellationToken.None);
        }

        var outOfDate = await OutOfDateAsync(document);
        Assert.Equal([202604], outOfDate);

        var again = await PressAsync(builder, document, screen: 202601, Press.AddMinutes(20));

        Assert.Contains(202604, again.Steps);
        Assert.Empty(await OutOfDateAsync(document));
    }

    private async Task<int[]> OutOfDateAsync(TestDocument document)
    {
        await using var db = Sql.CreateContext();
        var stale = await new DocumentCalcStatusStore(db).StaleMonthsAsync(
            document.DocumentId, document.ProjectId, Months[0], Year, CancellationToken.None);
        return [.. stale.Select(m => m.PeriodKey)];
    }
}
