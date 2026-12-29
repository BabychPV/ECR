using System.Text.Json;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>A synchronization that is queued again after its process has ended (F347).</content>
public sealed partial class SourceEventSyncAnnualTests
{
    /// <summary>
    /// A person confirms the removal of 12 rows, the job removes them, and its stored row outlives it. Until it runs again 11 others are gone from the
    /// source: nobody has confirmed those, so nothing is removed and the question is asked again.
    /// </summary>
    /// <remarks>Mutation: the recovered job keeps the confirmation - 11 rows are removed: red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F347")]
    public async Task A_recovered_job_does_not_remove_rows_nobody_has_confirmed()
    {
        await using var stand = await ArrangeAsync();
        var events = Enumerable.Range(0, 24).Select(i => Ev($"E{i:00}", Feb.AddDays(i * 7), 1m)).ToArray();
        var source = new FakeEventSource(events);
        await RunAsync(stand, source);

        source.Result = new SourceEventResult(events[..12], false, null);
        var confirmed = JsonSerializer.Serialize(
            new SourceEventSyncRequest(stand.EntityId, null, Now, true, [new SourceEventRemovalConfirmation(stand.MapId, 12)]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await RunAsync(stand, source, payload: confirmed);
        var left = await RowKeysAsync(stand);
        Assert.Equal(12, left.Count);

        source.Result = new SourceEventResult(events[..1], false, null);
        var again = await RecoveredAsync(stand.EntityId, confirmed);
        Assert.Equal(Now, SourceEventSyncRequest.Parse(again).ToUtc);
        var progress = new CapturingProgress();
        await RunAsync(stand, source, payload: again, progress: progress);

        Assert.Equal(left, await RowKeysAsync(stand));
        Assert.Equal(11, SourceEventSyncOutcome.RemovalBlockOf("Succeeded", progress.Last)!.Candidates);
    }

    /// <summary>What the job gets when its stored row is queued again.</summary>
    private async Task<object> RecoveredAsync(int entityId, string payload)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
        var store = new QuartzDelayedJobStore(db);
        var key = $"{nameof(ISourceEventSyncJob)}~{SourceEventSyncTarget.Of(entityId)}~";
        var code = typeof(ISourceEventSyncJob).FullName!;
        await store.SaveAsync(key + Guid.NewGuid().ToString("N"), code, payload, Now, null, Now, CancellationToken.None);

        object? queued = null;
        var newId = key + Guid.NewGuid().ToString("N");
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        scheduler.EnqueueCoalescedDelayedAsync<ISourceEventSyncJob>(default!, default, default, default, default).ReturnsForAnyArgs(async call =>
        {
            queued = call.ArgAt<object?>(1);
            await store.SaveAsync(newId, code, "{}", Now, null, Now, CancellationToken.None);
            return newId;
        });

        Assert.Equal(1, await QuartzDelayedJobRecovery.RecoverAsync(store, scheduler, new SystemClock(), null, CancellationToken.None));
        await store.DeleteAsync(newId, CancellationToken.None);
        return queued!;
    }
}
