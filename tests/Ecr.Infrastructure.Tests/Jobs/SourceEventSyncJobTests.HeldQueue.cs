using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-memory-queue-pending: rows of events that are gone from the source are removed in a transaction of their own; with the queue in memory
/// their recalculation is queued at the end of the run. Until then, and when it cannot be queued, the month may not be approved.
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-pending")]
    public async Task Removed_rows_hold_the_month_until_their_recalculation_is_queued(bool queueFails)
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("E1", Start, End), Ev("E2", Start.AddHours(1), End.AddHours(1)));
        await RunAsync(stand, source);
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<EcrDbContext>();
        var named = $"\"documentId\":{stand.DocumentId},";
        await db.RecalcOutbox.Where(o => o.DispatchedAt == null && o.PayloadJson.Contains(named))
            .ExecuteUpdateAsync(o => o.SetProperty(x => x.DispatchedAt, DateTime.UtcNow));

        var between = 0;
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.EnlistsInCallerTransaction.Returns(false);
        trigger.RequestAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(async Task<string?> (_) =>
            {
                between = await WaitingAsync();
                if (queueFails)
                {
                    throw new InvalidOperationException("injected: the queue is unavailable");
                }

                return "job-1";
            });
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        source.Result = new SourceEventResult([Ev("E2", Start.AddHours(1), End.AddHours(1))], false, null);
        IExternalDataSource[] sources = [source];
        var job = ActivatorUtilities.CreateInstance<SourceEventSyncJob>(services, sources, clock, trigger);
        var run = () => job.ExecuteAsync(
            new SourceEventSyncRequest(stand.EntityId, From, Now), Substitute.For<IJobProgress>(), CancellationToken.None);
        if (queueFails)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(run);
        }
        else
        {
            await run();
        }

        Assert.Equal(["EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey));
        Assert.True(between == 1, $"The rows are removed, their recalculation is not queued, and {between} stored recalculations hold the month.");
        Assert.Equal(queueFails ? 1 : 0, await WaitingAsync());

        async Task<int> WaitingAsync()
        {
            await using var other = stand.Provider.CreateAsyncScope();
            return await other.ServiceProvider.GetRequiredService<EcrDbContext>().RecalcOutbox.AsNoTracking()
                .CountAsync(o => o.DispatchedAt == null && o.PayloadJson.Contains(named));
        }
    }
}
