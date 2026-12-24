using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: collected data mapped to columns holds the document from the commit of the write on.</summary>
public sealed partial class MaterializeTimeWeightedTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Written_values_hold_the_document_when_the_recalculation_is_not_enqueued()
    {
        await ChangeIntentGate.ClearAsync(sql.ConnectionString);
        var stand = await ArrangeAsync(new Field("SUM", AggregationKind.Sum, null, null, [new(MidJanuary, 3m), new(MidJanuary.AddHours(1), 4m)]));
        Task<string?> RefusalAsync()
            => ChangeIntentGate.RefusalAsync(sql.ConnectionString, stand.Chain.DocumentId, stand.Chain.PeriodKey.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWithAsync(stand, ChangeIntentGate.FailingTrigger()));
        Assert.Equal(7m, Assert.IsType<decimal>(await CellAsync(stand, stand.Columns[0])));
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync());

        Assert.Equal([(stand.Chain.DocumentId, 2026)], await ChangeIntentGate.RepairAsync(sql.ConnectionString));
        Assert.Null(await RefusalAsync());

        // The recalculation is enqueued: nothing is left in the outbox.
        var other = await ArrangeAsync(new Field("SUM", AggregationKind.Sum, null, null, [new(MidJanuary, 5m)]));
        await RunWithAsync(other, Substitute.For<ICalculationTrigger>());
        Assert.Equal(5m, Assert.IsType<decimal>(await CellAsync(other, other.Columns[0])));
        Assert.Equal(0, await ChangeIntentGate.WaitingAsync(sql.ConnectionString));
    }

    private async Task RunWithAsync(Stand stand, ICalculationTrigger trigger)
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        await ActivatorUtilities
            .CreateInstance<MaterializeCollectedDataJob>(scope.ServiceProvider, trigger, (IClock)new TestClock(Now))
            .ExecuteAsync(
                new MaterializeTask(
                    stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                    stand.Chain.PeriodKey.Value,
                    new DateTime(2026, 1, 9, 0, 0, 0, DateTimeKind.Utc),
                    new DateTime(2026, 1, 16, 0, 0, 0, DateTimeKind.Utc)),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
    }
}
