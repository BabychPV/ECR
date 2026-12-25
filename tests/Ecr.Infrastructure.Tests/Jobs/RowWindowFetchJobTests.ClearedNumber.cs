// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.ClearedNumber.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F145: a person empties a cell that the time window of its row fills. The next load brings the number of the source again.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The window has been read to its end, so nobody would ask for it again; the emptied cell is asked for once. A number the person typed
    /// before does not hold the cell either: an empty cell holds nothing.
    /// </summary>
    /// <param name="typedBefore">The person typed a number over the one of the source first.</param>
    /// <param name="monthOfTarget">The column belongs to this month, so the cell lies in another month than the row.</param>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task A_cell_a_person_emptied_gets_the_number_of_its_window_again(bool typedBefore, int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        Assert.Equal(5m, await NumberAsync(stand));
        if (typedBefore)
        {
            await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, 42m));
            await RunAsync(stand, source, now: Now.AddMinutes(30));
            Assert.Equal(42m, await NumberAsync(stand));
        }

        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        Assert.Null(await NumberAsync(stand));
        await RunAsync(stand, source, now: Now.AddHours(1));
        Assert.Equal(5m, await NumberAsync(stand));

        var asked = source.Requests.Count;
        await RunAsync(stand, source, now: Now.AddHours(2));
        Assert.Equal(asked, source.Requests.Count);
    }

    /// <summary>The month that keeps the emptied cell is approved: the source is not asked and the cell stays as it was approved.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task An_emptied_cell_of_an_approved_month_stays_empty()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        await ApproveJanuaryAsync(stand);

        await RunAsync(stand, source, now: Now.AddHours(1));

        Assert.Null(await NumberAsync(stand));
        Assert.Single(source.Requests);
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>Nothing else is waiting in the table: the hourly job has to find it because of the emptied cell, and once it is filled no more.</summary>
    /// <param name="monthOfTarget">The column belongs to this month, so the cell lies in another month than the row.</param>
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F145")]
    public async Task The_hourly_job_finds_the_table_of_an_emptied_cell(int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);
        Assert.False(await IsQueuedHourlyAsync(stand));

        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, null));
        Assert.True(await IsQueuedHourlyAsync(stand));

        await RunAsync(stand, source, now: DateTime.UtcNow.AddSeconds(1));
        Assert.False(await IsQueuedHourlyAsync(stand));
    }

    private async Task<bool> IsQueuedHourlyAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(DateTime.UtcNow);
        await new RowWindowRefetchJob(db, jobs, clock).ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        return jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>().Any(r => r.TableInstanceId == stand.InstanceId);
    }

    private async Task<decimal?> NumberAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == stand.VolumeColumn).Select(c => c.ValueNumeric).SingleOrDefaultAsync();
    }

    private async Task ApproveJanuaryAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var sheet = await db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == stand.InstanceId)
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).SingleAsync();
        var january = new ApprovalState(stand.DocumentId, sheet, 202601);
        january.Submit(userId: 1, Now);
        january.Approve(userId: 1, Now);
        db.ApprovalStates.Add(january);
        await db.SaveChangesAsync();
    }
}
