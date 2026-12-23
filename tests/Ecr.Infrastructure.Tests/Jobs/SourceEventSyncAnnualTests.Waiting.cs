// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncAnnualTests.Waiting.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-held-back-values: events of an approved sheet wait for its return as long as the source has them.</summary>
public sealed partial class SourceEventSyncAnnualTests
{
    /// <summary>
    /// A new and a changed event wait. After a complete reading without it, an event waits no longer; a partial reading says nothing. After
    /// the return the rest is written.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Events_of_an_approved_sheet_wait_until_written_or_deleted_at_the_source()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("FEB", Feb, 1m), Ev("MAY", May, 1m));
        await RunAsync(stand, source);
        Assert.Empty(await WaitingRowsAsync(stand));

        await using (var db = sql.CreateContext())
        {
            var state = new ApprovalState(stand.DocumentId, stand.SheetDefId, 202601);
            state.Submit(userId: 1, Now);
            state.Approve(userId: 1, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m), Ev("MAY", May, 5m), Ev("JUL", Jul, 1m)], false, null);
        await RunAsync(stand, source);
        Assert.Equal(["EF-JUL", "EF-MAY"], await WaitingRowsAsync(stand));
        Assert.Equal(1m, await VolumeAsync(stand, "EF-MAY"));

        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m)], true, null);
        await RunAsync(stand, source);
        Assert.Equal(["EF-JUL", "EF-MAY"], await WaitingRowsAsync(stand));

        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m), Ev("MAY", May, 5m)], false, null);
        await RunAsync(stand, source);
        Assert.Equal(["EF-MAY"], await WaitingRowsAsync(stand));

        await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {stand.DocumentId}");
        await RunAsync(stand, source);
        Assert.Empty(await WaitingRowsAsync(stand));
        Assert.Equal(5m, await VolumeAsync(stand, "EF-MAY"));
    }

    private async Task<List<string>> WaitingRowsAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return await db.WaitingCellValues.AsNoTracking()
            .Where(w => w.DocumentId == stand.DocumentId)
            .Select(w => w.RowKey).Distinct().OrderBy(k => k)
            .ToListAsync();
    }
}
