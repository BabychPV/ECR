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

/// <summary>integ-recalc-self-heal: values of row windows hold the document from the commit of the write on.</summary>
public sealed partial class RowWindowFetchJobTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Written_values_hold_the_document_when_the_recalculation_is_not_enqueued()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Total, u => (u.PerHourId, u.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ChangeIntentGate.ClearAsync(sql.ConnectionString);
        var source = new FakeWindowSource(Result(3348m));
        Task<string?> RefusalAsync() => ChangeIntentGate.RefusalAsync(sql.ConnectionString, stand.DocumentId, 202601);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWithAsync(stand, source, ChangeIntentGate.FailingTrigger()));
        Assert.Equal(0.93m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync());

        Assert.Equal([(stand.DocumentId, 2026)], await ChangeIntentGate.RepairAsync(sql.ConnectionString));
        Assert.Null(await RefusalAsync());

        await AddRowAsync(stand, "R2", LocalStart, LocalEnd);
        await RunWithAsync(stand, source, Substitute.For<ICalculationTrigger>());
        Assert.Equal(0.93m, (await CellsAsync(stand, "R2"))[stand.VolumeColumn].Numeric);
        Assert.Equal(0, await ChangeIntentGate.WaitingAsync(sql.ConnectionString));
    }

    private static async Task RunWithAsync(Stand stand, FakeWindowSource source, ICalculationTrigger trigger)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        await ActivatorUtilities
            .CreateInstance<RowWindowFetchJob>(
                scope.ServiceProvider, new IExternalDataSource[] { source }, trigger, (IClock)new TestClock(Now))
            .ExecuteAsync(
                new RowWindowFetchRequest(stand.InstanceId, 202601), Substitute.For<IJobProgress>(), CancellationToken.None);
    }
}
