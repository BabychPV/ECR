using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-memory-queue-pending: the refresh from a permit queues its recalculation after the commit when the queue is in memory. Until then,
/// and when it cannot be queued, the month may not be approved with the old numbers.
/// </summary>
public sealed partial class PermitRuntimeRowsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-pending")]
    public async Task Refresh_holds_the_month_until_its_recalculation_is_queued(bool queueFails)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        await scene.H.SeedPermitAsync(Type, $"N3{_tag}", "Site A", new DateOnly(2026, 1, 15), null, true, ("NEW1", 1m, null));
        await using (var db = scene.NewContext())
        {
            // What the rows of the arrangement have left: their recalculation is not the subject.
            var named = $"\"documentId\":{scene.DocumentId},";
            await db.RecalcOutbox.Where(o => o.DispatchedAt == null && o.PayloadJson.Contains(named))
                .ExecuteUpdateAsync(o => o.SetProperty(x => x.DispatchedAt, DateTime.UtcNow));
        }

        Assert.Equal(CascadePendingReason.None, await ReasonAsync(scene));

        var between = CascadePendingReason.None;
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(false);
        jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(async call =>
            {
                between = await ReasonAsync(scene);
                return queueFails ? throw new InvalidOperationException("injected: the queue is unavailable") : "job-1";
            });

        await using (var db = scene.NewContext())
        {
            // The outbox of the application on the context of the handler, as the container gives it.
            var services = new ServiceCollection();
            await using var provider = services.BuildServiceProvider();
            var outbox = new RecalcOutbox(db, provider.GetRequiredService<IServiceScopeFactory>(), new TestClock(Now));
            var refresh = () => NewHandler(db, jobs, outbox: outbox)
                .HandleAsync(scene.DocumentId, $"B{_tag}", January.Value, profile, default);
            if (queueFails)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(refresh);
            }
            else
            {
                Assert.Equal(1, (await refresh()).Added);
            }
        }

        Assert.True(between != CascadePendingReason.None, "The refresh is saved, its job is not queued, and nothing holds the month.");
        Assert.Equal(queueFails, await ReasonAsync(scene) != CascadePendingReason.None);
    }

    private static async Task<CascadePendingReason> ReasonAsync(Scene scene)
    {
        await using var db = scene.NewContext();
        ISourceCascadePendingGate gate = new SourceCascadePendingGate(db);
        return await gate.GetPendingReasonAsync(scene.DocumentId, January.Value, default);
    }
}
