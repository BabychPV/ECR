// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncAnnualTests.Waiting.cs
using System.Reflection;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-held-back-values: events of an approved sheet wait for its return as long as the source has them.</summary>
public sealed partial class SourceEventSyncAnnualTests
{
    /// <summary>
    /// A new and a changed event wait. After a complete reading without it, an event waits no longer; a partial reading says nothing. After
    /// the return the rest is written.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Events_of_an_approved_sheet_wait_until_written_or_deleted_at_the_source()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("FEB", Feb, 1m), Ev("MAY", May, 1m));
        await RunAsync(stand, source);
        Assert.Empty(await WaitingRowsAsync(stand));

        await ApproveSheetAsync(stand);
        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m), Ev("MAY", May, 5m), Ev("JUL", Jul, 1m)], false, null);
        await RunAsync(stand, source, at: Now.AddHours(1));
        Assert.Equal(["EF-JUL", "EF-MAY"], await WaitingRowsAsync(stand));
        Assert.Equal(1m, await VolumeAsync(stand, "EF-MAY"));

        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m)], true, null);
        await RunAsync(stand, source, at: Now.AddHours(2));
        Assert.Equal(["EF-JUL", "EF-MAY"], await WaitingRowsAsync(stand));

        // The source has it, but only as a copy of the day template, which is never written: that is not a deletion.
        source.Result = new SourceEventResult(
            [Ev("FEB", Feb, 1m), Ev("MAY", May, 5m), Ev("JUL", Jul, 1m) with { TemplateName = "FlareEvent_Day" }], false, null);
        await RunAsync(stand, source, at: Now.AddHours(2).AddMinutes(30));
        Assert.Equal(["EF-JUL", "EF-MAY"], await WaitingRowsAsync(stand));

        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m), Ev("MAY", May, 5m)], false, null);
        await RunAsync(stand, source, at: Now.AddHours(3));
        Assert.Equal(["EF-MAY"], await WaitingRowsAsync(stand));

        await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {stand.DocumentId}");
        await RunAsync(stand, source, at: Now.AddHours(4));
        Assert.Empty(await WaitingRowsAsync(stand));
        Assert.Equal(5m, await VolumeAsync(stand, "EF-MAY"));
    }

    /// <summary>
    /// The sheet is returned after the run has planned to leave its events: the run writes nothing past the links of the events. The sync
    /// that the return queues writes them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Events_of_a_sheet_returned_meanwhile_are_not_written_by_the_run_that_left_them()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("FEB", Feb, 1m));
        await RunAsync(stand, source);
        await ApproveSheetAsync(stand);
        source.Result = new SourceEventResult([Ev("FEB", Feb, 3m), Ev("JUL", Jul, 1m)], false, null);

        await using var provider = BuildProvider(
            beforeLocks: () => ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {stand.DocumentId}"));
        await RunAsync(stand with { Provider = provider }, source, at: Now.AddHours(1));
        Assert.Equal(["EF-FEB"], await RowKeysAsync(stand));
        Assert.Equal(1m, await VolumeAsync(stand, "EF-FEB"));

        await RunAsync(stand, source, at: Now.AddHours(2));
        Assert.Equal(["EF-FEB", "EF-JUL"], await RowKeysAsync(stand));
        Assert.Equal(3m, await VolumeAsync(stand, "EF-FEB"));
        Assert.Empty(await WaitingRowsAsync(stand));
    }

    /// <summary>The lock is refused while the waiting events are recorded: the sync ends as usual, and the next one records them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Refused_lock_while_recording_does_not_fail_the_sync()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("FEB", Feb, 1m));
        await RunAsync(stand, source);
        await ApproveSheetAsync(stand);
        source.Result = new SourceEventResult([Ev("FEB", Feb, 1m), Ev("JUL", Jul, 1m)], false, null);

        await using var provider = BuildProvider(beforeLocks: () => throw new BusinessRuleException("ECR-DOC-4091", "Busy (test)."));
        await RunAsync(stand with { Provider = provider }, source, at: Now.AddHours(1));
        Assert.Empty(await WaitingRowsAsync(stand));

        await RunAsync(stand, source, at: Now.AddHours(2));
        Assert.Equal(["EF-JUL"], await WaitingRowsAsync(stand));
    }

    /// <summary>Events of an approved sheet that have not changed since they were written are not compared again at every sync.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Unchanged_events_of_an_approved_sheet_are_left_alone()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("FEB", Feb, 1m), Ev("MAY", May, 1m));
        await RunAsync(stand, source);
        await ApproveSheetAsync(stand);

        var calls = new List<string>();
        await using var provider = BuildProvider(patcherCalls: calls);
        await RunAsync(stand with { Provider = provider }, source, at: Now.AddHours(1));

        Assert.Empty(calls);
    }

    private async Task ApproveSheetAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var state = new ApprovalState(stand.DocumentId, stand.SheetDefId, 202601);
        state.Submit(userId: 1, Now);
        state.Approve(userId: 1, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>Puts a step before the calls of a service; the name of the method decides which.</summary>
    private static void Hook<TService>(IServiceCollection services, Func<string, Func<Task>?> before)
        where TService : class
    {
        var type = services.Last(s => s.ServiceType == typeof(TService)).ImplementationType!;
        services.AddScoped(sp => HookedService<TService>.Over((TService)ActivatorUtilities.CreateInstance(sp, type), before));
    }

#pragma warning disable CA1852 // DispatchProxy derives from this type at run time, so it can't be sealed.
    private class HookedService<TService> : DispatchProxy
#pragma warning restore CA1852
        where TService : class
    {
        private TService _inner = null!;
        private Func<string, Func<Task>?> _before = null!;

        public static TService Over(TService inner, Func<string, Func<Task>?> before)
        {
            var proxy = Create<TService, HookedService<TService>>();
            var hook = (HookedService<TService>)(object)proxy;
            hook._inner = inner;
            hook._before = before;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_before(targetMethod!.Name) is { } step)
            {
                Task.Run(step).GetAwaiter().GetResult();
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    private async Task<List<string>> WaitingRowsAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return await db.WaitingCellValues.AsNoTracking()
            .Where(w => w.DocumentId == stand.DocumentId)
            .Select(w => w.RowKey).Distinct().OrderBy(k => k)
            .ToListAsync();
    }
}
