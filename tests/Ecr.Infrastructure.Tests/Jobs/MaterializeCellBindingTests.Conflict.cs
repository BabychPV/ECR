// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.Conflict.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// The row was changed at every attempt: nothing is written, so the same job comes again. An ordinary collection
    /// reads only its own window, and an older month would be left without its number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-refresh-button-and-hold")]
    public async Task Job_comes_again_when_its_cells_met_a_conflict_at_every_attempt()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        var patcher = Substitute.For<ICellPatcher>();
        patcher.ApplyIntegrationBatchAsync(Arg.Any<IReadOnlyList<IntegrationInstanceWrite>>(), Arg.Any<CancellationToken>())
            .Returns(call => [.. ((IReadOnlyList<IntegrationInstanceWrite>)call[0])
                .Select(w => new IntegrationBatchOutcome(new IntegrationWriteResult(0, [], WriteConflicts: ["ROW:M1"]), null))]);
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var jobs = services.GetRequiredService<IBackgroundJobScheduler>();
        var job = ActivatorUtilities.CreateInstance<MaterializeCollectedDataJob>(services, patcher);

        await job.ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);

        await jobs.Received(1).EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
            Arg.Any<string>(), Arg.Is<object?>(p => p is MaterializeTask && ((MaterializeTask)p).TableInstanceId == stand.Chain.TableInstanceId),
            Arg.Is<TimeSpan>(d => d > TimeSpan.Zero), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }
}
