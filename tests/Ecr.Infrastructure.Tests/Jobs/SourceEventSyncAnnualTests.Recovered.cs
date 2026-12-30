using System.Text.Json;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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

    /// <summary>
    /// Two mappings have too many rows to remove, and the confirmation fits only one of them: that one is done, the other is asked again, with the
    /// reason that is true for it.
    /// </summary>
    /// <param name="second">What the confirmation says about the second mapping.</param>
    /// <param name="reasons">Changed, without rows, not confirmed.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F373")]
    [InlineData("other rows", "True  ")]
    [InlineData("no rows", " True ")]
    [InlineData("nothing", "  True")]
    public async Task One_mapping_is_done_and_the_other_is_asked_again_with_its_reason(string second, string reasons)
    {
        await using var stand = await ArrangeAsync();
        var other = await SecondMappingAsync(stand);
        var events = Enumerable.Range(0, 12).Select(i => Ev($"E{i:00}", Feb.AddDays(i * 7), 1m)).ToArray();
        var source = new FakeEventSource(events);
        await RunAsync(stand, source);
        Assert.Equal((12, 12), ((await RowKeysAsync(stand)).Count, (await RowKeysAsync(other)).Count));

        source.Result = new SourceEventResult(events[..1], false, null);
        var asked = new CapturingProgress();
        await RunAsync(stand, source, progress: asked);
        var shown = SourceEventSyncOutcome.RemovalBlockOf("Succeeded", asked.Last)!.PerMap!;
        Assert.Equal(new[] { stand.MapId, other.MapId }.Order(), shown.Select(s => s.MapId).Order());

        SourceEventRemovalConfirmation[] confirmed =
        [
            shown.Single(s => s.MapId == stand.MapId),
            .. shown.Where(s => s.MapId == other.MapId && second != "nothing").Select(s => s with { Rows = second == "no rows" ? null : "other___" }),
        ];
        await RunAsync(stand, source, confirm: confirmed, progress: asked);

        Assert.Equal((1, 12), ((await RowKeysAsync(stand)).Count, (await RowKeysAsync(other)).Count));
        var block = SourceEventSyncOutcome.RemovalBlockOf("Succeeded", asked.Last)!;
        Assert.Equal(reasons, $"{block.Changed} {block.WithoutRows} {block.NotConfirmed}");
        Assert.Equal(shown.Single(s => s.MapId == other.MapId), Assert.Single(block.PerMap!));

        await RunAsync(stand, source, confirm: block.PerMap);
        Assert.Equal(["EF-E00"], await RowKeysAsync(other));
    }

    /// <summary>The same events go into a second document too.</summary>
    private async Task<Stand> SecondMappingAsync(Stand stand)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(
            periodKey: 202601, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic, ct: CancellationToken.None);
        await ExecuteAsync($"UPDATE doc.Period SET PeriodEnd = '2026-12-31' WHERE ProjectId = {chain.ProjectId} AND PeriodKey = 202601");
        await using var db = builder.CreateContext();
        (await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == 202601)).TransitionTo(PeriodState.Open, Now);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var start = new ColumnDef(chain.TableDefId, EcrCode.Create($"START_{tag}"), Name("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(chain.TableDefId, EcrCode.Create($"END_{tag}"), Name("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync(CancellationToken.None);

        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == chain.TableDefId).ToDictionaryAsync(c => c.Id);
        var map = SourceEventMap.Create(
            stand.EntityId,
            chain.DocumentId,
            await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == chain.TableDefId),
            [
                new(columns[start.Id], SourceEventMap.StartAttribute),
                new(columns[end.Id], SourceEventMap.EndAttribute),
                new(columns[chain.ColumnDefIds[0]], SourceEventMap.NameAttribute),
                new(columns[chain.ColumnDefIds[1]], "Volume"),
            ],
            SourceEventVolumeMode.EventAttribute);
        db.SourceEventMaps.Add(map);
        await db.SaveChangesAsync(CancellationToken.None);
        return stand with
        {
            ProjectId = chain.ProjectId, TableDefId = chain.TableDefId, SheetDefId = chain.SheetDefId, MapId = map.Id,
            DocumentId = chain.DocumentId, InstanceId = chain.TableInstanceId, VolumeColumn = chain.ColumnDefIds[1],
        };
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
