// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.Waiting.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-held-back-values: the whole way of a collected number whose month is approved, through the real job.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <param name="returned">
    /// The month is returned and the next run writes the number; otherwise the source goes back to the number the cell has already: the job
    /// then gives the writer nothing, and still nothing may be left waiting.
    /// </param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Collected_number_of_an_approved_month_waits_until_it_is_written_or_needs_no_write(bool returned)
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await using var provider = BuildProvider();
        await RunInScopeAsync(provider, stand);
        Assert.Equal(744m, await stand.CellAsync(stand.Month(1)));
        Assert.Empty(await WaitingAsync(stand));

        var january = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, stand.Chain.PeriodKey.Value);
        january.Submit(userId: 1, AfterAll);
        january.Approve(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(january);
        await stand.Db.SaveChangesAsync();
        await stand.PointsAsync(Local2026.AddMinutes(30), 10, _ => 1m);
        await RunInScopeAsync(provider, stand);

        Assert.Equal(744m, await stand.CellAsync(stand.Month(1)));
        var waits = Assert.Single(await WaitingAsync(stand));
        Assert.Equal(("754", WaitingValueReason.ApprovedMonth, WaitingValueOrigin.Collection), (waits.Value, waits.Reason, waits.Origin));
        Assert.Equal((stand.EntityId, stand.Month(1), stand.Chain.PeriodKey.Value), (waits.SourceEntityId, waits.ColumnDefId, waits.PeriodKey));

        if (returned)
        {
            await stand.Db.ApprovalStates.Where(a => a.DocumentId == stand.Chain.DocumentId).ExecuteDeleteAsync();
        }
        else
        {
            var half = Local2026.AddMinutes(30);
            await stand.Db.RawDataPoints
                .Where(p => p.SourceEntityId == stand.EntityId && p.Timestamp.Minute == half.Minute)
                .ExecuteDeleteAsync();
        }

        await RunInScopeAsync(provider, stand);
        Assert.Equal(returned ? 754m : 744m, await stand.CellAsync(stand.Month(1)));
        Assert.Empty(await WaitingAsync(stand));
    }

    private static Task<List<WaitingCellValue>> WaitingAsync(Stand stand)
        => stand.Db.WaitingCellValues.AsNoTracking().Where(w => w.DocumentId == stand.Chain.DocumentId).ToListAsync();
}
