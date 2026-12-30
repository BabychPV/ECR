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
    /// source: nobody has confirmed those, so nothing is removed and the question is asked again, with its reason. The rows that were confirmed and
    /// are still there are removed by the second run.
    /// </summary>
    /// <param name="removed">The first run has removed them; otherwise the process ended before.</param>
    /// <remarks>Mutation: only the number is compared, as before F373 - 11 rows are removed: red.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F373")]
    public async Task A_recovered_job_does_not_remove_rows_nobody_has_confirmed(bool removed)
    {
        await using var stand = await ArrangeAsync();
        var events = Enumerable.Range(0, 24).Select(i => Ev($"E{i:00}", Feb.AddDays(i * 7), 1m)).ToArray();
        var source = new FakeEventSource(events);
        await RunAsync(stand, source);

        source.Result = new SourceEventResult(events[..12], false, null);
        var asked = new CapturingProgress();
        await RunAsync(stand, source, progress: asked);
        var confirmed = JsonSerializer.Serialize(
            new SourceEventSyncRequest(stand.EntityId, null, Now, true, SourceEventSyncOutcome.RemovalBlockOf("Succeeded", asked.Last)!.PerMap),
            JsonSerializerOptions.Web);
        if (removed)
        {
            await RunAsync(stand, source, payload: confirmed);
            source.Result = new SourceEventResult(events[..1], false, null);
        }

        var before = await RowKeysAsync(stand);
        var again = await RecoveredAsync(stand.EntityId, confirmed);
        var progress = new CapturingProgress();
        await RunAsync(stand, source, payload: again, progress: progress);

        var left = await RowKeysAsync(stand);
        var block = SourceEventSyncOutcome.RemovalBlockOf("Succeeded", progress.Last);
        Assert.Equal(12, left.Count);
        Assert.Equal(removed ? 12 : 24, before.Count);
        Assert.Equal(removed ? "11 True" : " ", $"{block?.Candidates} {block?.Changed}");
    }

    /// <summary>
    /// The attempt that comes again after a failure has the same confirmation: 11 rows are confirmed, and by then 11 others are missing. The number is
    /// the same, the rows are not.
    /// </summary>
    /// <remarks>Mutation: only the number is compared, as before F373 - 11 rows nobody has seen are removed: red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F373")]
    public async Task As_many_other_rows_are_not_what_was_confirmed()
    {
        await using var stand = await ArrangeAsync();
        var events = Enumerable.Range(0, 24).Select(i => Ev($"E{i:00}", Feb.AddDays(i * 7), 1m)).ToArray();
        var source = new FakeEventSource(events);
        await RunAsync(stand, source);
        source.Result = new SourceEventResult(events[11..], false, null);
        var asked = new CapturingProgress();
        await RunAsync(stand, source, progress: asked);
        var shown = SourceEventSyncOutcome.RemovalBlockOf("Succeeded", asked.Last)!.PerMap;

        source.Result = new SourceEventResult(events[..13], false, null);
        await RunAsync(stand, source, confirm: shown, progress: asked);

        Assert.Equal(24, (await RowKeysAsync(stand)).Count);
        var block = SourceEventSyncOutcome.RemovalBlockOf("Succeeded", asked.Last)!;
        Assert.Equal((11, true), (block.Candidates, block.Changed));
        Assert.NotEqual(shown!.Single().Rows, block.PerMap!.Single().Rows);
        await RunAsync(stand, source, confirm: block.PerMap);
        Assert.Equal(13, (await RowKeysAsync(stand)).Count);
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
