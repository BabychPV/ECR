using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A pass over the rows that goes on in a second job, and a repeat that is asked for meanwhile.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The second half of a pass waits in the queue. A refresh reads a row, meets an edit and asks for a repeat; the queue joins the two requests
    /// and keeps the one that waits, with the start of the pass in it. The row, whose window has not changed, is read by that job all the same.
    /// Before, it counted as read in the pass, and without the refresh nobody read it again. A row that only failed is not read twice in a pass.
    /// </summary>
    /// <remarks>Mutation: run the continuation of a pass with the request as it came.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task A_repeat_that_joins_the_rest_of_a_pass_reads_the_row_that_was_being_changed(bool busy)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var target = RowWindowFetchTarget.Of(stand.InstanceId);
        var key = DbBackgroundJobScheduler.TargetKeyOf<IRowWindowFetchJob>(target);
        var began = Now.AddDays(1);
        try
        {
            await using (var scope = stand.Provider.CreateAsyncScope())
            {
                await QueueOf(scope.ServiceProvider.GetRequiredService<EcrDbContext>()).EnqueueCoalescedAsync<IRowWindowFetchJob>(
                    target, new RowWindowFetchRequest(stand.InstanceId, 202601) { TriedSince = began }, CancellationToken.None);
            }

            await using (var scope = stand.Provider.CreateAsyncScope())
            {
                var editing = Substitute.For<ICellPatcher>();
                editing.ApplyIntegrationAsync(
                        Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                        Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
                    .Returns(call => new IntegrationWriteResult(
                        0, [], WriteConflicts: [.. ((IReadOnlyList<IntegrationCellValue>)call[3]).Select(c => $"{c.RowKey}:VOL")]));
                var refresh = JobAt(scope.ServiceProvider, new FakeWindowSource(Result(5m)) { Fail = _ => !busy }, editing, began.AddMinutes(1));
                await refresh.FetchPortionAsync(
                    new RowWindowFetchRequest(stand.InstanceId, 202601), began.AddMinutes(1), Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            await using var db = sql.CreateContext();
            var payload = Assert.Single(await db.JobProgresses.AsNoTracking().Where(j => j.TargetKey == key).Select(j => j.Payload).ToListAsync());
            Assert.Equal(began, RowWindowFetchRequest.Parse(payload).TriedSince);

            var source = new FakeWindowSource(Result(5m));
            await using (var scope = stand.Provider.CreateAsyncScope())
            {
                var job = JobAt(scope.ServiceProvider, source, scope.ServiceProvider.GetRequiredService<ICellPatcher>(), began.AddMinutes(2));
                await job.ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            Assert.Equal(busy ? 1 : 0, source.Requests.Count);
            Assert.Equal(
                busy ? RowWindowValueStatus.Fetched : RowWindowValueStatus.SourceError, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
            Assert.Equal(busy ? 5m : (decimal?)null, (await CellsAsync(stand, "R1")).GetValueOrDefault(stand.VolumeColumn)?.Numeric);
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
        }

        static RowWindowFetchJob JobAt(IServiceProvider services, FakeWindowSource source, ICellPatcher patcher, DateTime now)
        {
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(now);
            var db = services.GetRequiredService<EcrDbContext>();
            return new RowWindowFetchJob(db, [source], patcher, services.GetRequiredService<IntegrationActor>(), clock, QueueOf(db));
        }
    }

    /// <summary>The real queue in the database; nobody works on it here.</summary>
    private static DbBackgroundJobScheduler QueueOf(EcrDbContext db)
        => new(
            new DbJobQueue(db, new SystemClock()), new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()), new JobQueueSignal());
}
