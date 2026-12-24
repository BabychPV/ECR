using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: written rows of source events hold the document from the commit on.</summary>
public sealed partial class SourceEventSyncJobTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Written_rows_hold_the_document_when_the_recalculation_is_not_enqueued()
    {
        await using var stand = await ArrangeAsync();
        await ChangeIntentGate.ClearAsync(sql.ConnectionString);
        var february = new DateTime(2026, 2, 2, 9, 0, 0, DateTimeKind.Utc);
        var source = new FakeEventSource(
            Ev("E1", Start, End), Ev("E2", Start.AddHours(1), End.AddHours(1)), Ev("F1", february, february.AddMinutes(5)));
        Task<string?> RefusalAsync(int period) => ChangeIntentGate.RefusalAsync(sql.ConnectionString, stand.DocumentId, period);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWithAsync(stand, source, ChangeIntentGate.FailingTrigger()));
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync(202601));
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync(202602));
        Assert.All(await ChangeIntentGate.RepairAsync(sql.ConnectionString), r => Assert.Equal((stand.DocumentId, 2026), r));
        Assert.Null(await RefusalAsync(202601));

        // The recalculation is enqueued: nothing is left, neither after a write and a removal nor after a run without a change.
        source.Result = new SourceEventResult(
            [Ev("E3", Start.AddHours(2), End.AddHours(2)), Ev("F1", february, february.AddMinutes(5))], false, null);
        await RunWithAsync(stand, source, Substitute.For<ICalculationTrigger>());
        Assert.Contains("EF-E3", (await RowsAsync(stand)).Select(r => r.RowKey));
        Assert.Equal(0, await ChangeIntentGate.WaitingAsync(sql.ConnectionString));
        await RunWithAsync(stand, source, ChangeIntentGate.FailingTrigger());
        Assert.Equal(0, await ChangeIntentGate.WaitingAsync(sql.ConnectionString));
    }

    private static async Task RunWithAsync(Stand stand, FakeEventSource source, ICalculationTrigger trigger)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        await ActivatorUtilities
            .CreateInstance<SourceEventSyncJob>(
                scope.ServiceProvider, new IExternalDataSource[] { source }, trigger, (IClock)new TestClock(Now))
            .ExecuteAsync(
                new SourceEventSyncRequest(stand.EntityId, From, Now, false, null), Substitute.For<IJobProgress>(), CancellationToken.None);
    }
}
