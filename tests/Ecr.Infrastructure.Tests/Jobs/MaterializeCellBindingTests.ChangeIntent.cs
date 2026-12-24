using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: PI values in cells hold the document from the commit of the write on.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// The values are in the cells, the recalculation could not be enqueued: approval is refused with a text that says what to do, until
    /// the dispatcher has enqueued it. A run whose recalculation is enqueued leaves nothing, and so does one that writes nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Written_values_hold_the_document_when_the_recalculation_is_not_enqueued()
    {
        await ChangeIntentGate.ClearAsync(sql.ConnectionString);
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var _ = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await using var provider = BuildProvider();
        var document = stand.Chain.DocumentId;
        Task<string?> RefusalAsync() => ChangeIntentGate.RefusalAsync(sql.ConnectionString, document, stand.Chain.PeriodKey.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWithAsync(provider, stand, ChangeIntentGate.FailingTrigger()));
        Assert.Equal(744m, await stand.CellAsync(stand.Month(1)));
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync());

        // The next collection has nothing new to write, so only the intent remembers the old number.
        await RunWithAsync(provider, stand, Substitute.For<ICalculationTrigger>());
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync());

        Assert.Equal([(document, 2026)], await ChangeIntentGate.RepairAsync(sql.ConnectionString));
        Assert.Null(await RefusalAsync());

        await stand.PointsAsync(Local2026.AddMinutes(30), 10, _ => 1m);
        await RunWithAsync(provider, stand, Substitute.For<ICalculationTrigger>());
        Assert.Equal(754m, await stand.CellAsync(stand.Month(1)));
        Assert.Equal(0, await ChangeIntentGate.WaitingAsync(sql.ConnectionString));
    }

    private static async Task RunWithAsync(ServiceProvider provider, Stand stand, ICalculationTrigger trigger)
    {
        await using var scope = provider.CreateAsyncScope();
        await ActivatorUtilities
            .CreateInstance<MaterializeCollectedDataJob>(scope.ServiceProvider, trigger, (IClock)new TestClock(AfterAll))
            .ExecuteAsync(
                new MaterializeTask(
                    stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                    stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31), true),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
    }
}
