using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-recalc-self-heal: the rows and limits of a permit, created while tables open or after the return of a sheet, hold the document
/// until their recalculation is enqueued.
/// </summary>
public sealed partial class PermitRuntimeRowsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Rows_of_a_permit_hold_the_document_when_the_recalculation_is_not_enqueued(bool afterReturn)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        await ChangeIntentGate.ClearAsync(sql.ConnectionString);
        Task<string?> RefusalAsync() => ChangeIntentGate.RefusalAsync(sql.ConnectionString, scene.DocumentId, January.Value);

        await CreateRowsAsync(scene, FailingQueue(), afterReturn);
        Assert.Equal(3, (await scene.RowsAsync()).Count);
        Assert.Equal(SourceCascadePendingCheck.MessageKey, await RefusalAsync());

        Assert.Equal([(scene.DocumentId, January.Value / 100)], await ChangeIntentGate.RepairAsync(sql.ConnectionString));
        Assert.Null(await RefusalAsync());
    }

    /// <summary>The recalculation is enqueued, or there is nothing to recalculate: nothing is left in the outbox.</summary>
    [Theory]
    [InlineData("Site A", false)]
    [InlineData("Site A", true)]
    [InlineData("Nowhere", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Rows_of_a_permit_leave_no_intent_without_a_failure(string facility, bool afterReturn)
    {
        var scene = await ArrangeAsync(facility: facility);
        await using var _ = scene.H;
        await ChangeIntentGate.ClearAsync(sql.ConnectionString);

        await CreateRowsAsync(scene, facility == "Nowhere" ? FailingQueue() : Substitute.For<IBackgroundJobScheduler>(), afterReturn);

        Assert.Equal(0, await ChangeIntentGate.WaitingAsync(sql.ConnectionString));
        Assert.Null(await ChangeIntentGate.RefusalAsync(sql.ConnectionString, scene.DocumentId, January.Value));
    }

    private async Task CreateRowsAsync(Scene scene, IBackgroundJobScheduler jobs, bool afterReturn)
    {
        await using var db = scene.NewContext();
        if (!afterReturn)
        {
            Assert.Equal(1, await NewStore(db, permits: true, jobs).EnsureTableInstancesAsync(scene.DocumentId, January, default));
            return;
        }

        // The table was opened in a month that could not get rows; then its sheet is returned.
        Assert.Equal(1, await NewStore(db, permits: false).EnsureTableInstancesAsync(scene.DocumentId, January, default));
        var table = scene.Sheet.Doc.TableDefId;
        var sheet = await db.TableDefs.Where(t => t.Id == table).Select(t => t.SheetDefId).SingleAsync();
        await new MaterializationScheduler(db, jobs, permits: NewService(db))
            .CreatePermitRowsAfterSheetReturnAsync(scene.DocumentId, sheet, January.Value, default);
    }

    private static IBackgroundJobScheduler FailingQueue()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .ThrowsAsync(new InvalidOperationException("injected: the queue is unavailable"));
        return jobs;
    }
}
