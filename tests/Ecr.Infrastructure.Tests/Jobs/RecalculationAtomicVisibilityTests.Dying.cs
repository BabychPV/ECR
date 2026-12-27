using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// G10: a month that only the formulas of the template calculate (no methodology), and the process ends right after the switch. The next calculation
/// finds the new numbers there and has nothing to tell.
/// </summary>
public sealed partial class RecalculationAtomicVisibilityTests
{
    private static readonly DateTime InsideTheYear = new(2026, 6, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The sheet is submitted, or its month is closed for input: the next process writes the entry of that kind, once.</summary>
    /// <remarks>MUTATION: leave the sheets of the closed month out of the intent - red, no entry.</remarks>
    [Theory]
    [Trait("Finding", "G10")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_formulas_of_a_calculation_that_ended_at_the_switch_are_told_by_the_next_process(bool closedForInput)
    {
        await DyingCalculation.ClearOutboxAsync(sql);
        var world = await ArrangeAsync(periodKey: 202603, input: 5m, factor: 2m);
        await (closedForInput ? CloseForInputAsync(world) : SubmitAsync(world));
        var clock = new TestClock(InsideTheYear);
        var dies = new DyingCalculation.DiesAfterSwitch();
        await using (var process = DyingCalculation.Process(sql, clock, dies))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => DyingCalculation.RunAsync(
                process, new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.PeriodKey, TriggeredByUserId: 7),
                new ProbeRunner(world, ProbeMode.Complete), db => Runs(db, clock), db => Formulas(db, world, clock))));
        }

        Assert.True(dies.Dead, "precondition: the calculation got past the switch");
        Assert.Equal(10m, await OutputAsync(world));
        Assert.Equal(0, await EntriesAsync(world, closedForInput));

        clock.Advance(RecalcOutbox.CallerGrace + TimeSpan.FromSeconds(1));
        await using var next = DyingCalculation.Process(sql, clock);
        await DyingCalculation.DispatchAsync(next);

        Assert.Equal(1, await EntriesAsync(world, closedForInput));
        Assert.Equal(0, await EntriesAsync(world, !closedForInput));
        Assert.Equal(0, await DyingCalculation.OutboxAsync(sql, "DispatchedAt IS NULL"));
    }

    private static async Task SubmitAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, world.PeriodKey);
        state.Submit(userId: 5, InsideTheYear.AddMinutes(-5));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private static async Task CloseForInputAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        (await db.Projects.SingleAsync(p => p.Id == world.Doc.ProjectId)).Activate(InsideTheYear.AddDays(-1));
        var period = await db.Periods.SingleAsync(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == world.PeriodKey);
        period.AdvanceTo(PeriodState.Grace, InsideTheYear);
        period.AdvanceTo(PeriodState.Closed, InsideTheYear);
        await db.SaveChangesAsync();
    }

    private Task<int> EntriesAsync(World world, bool closedForInput)
        => CountAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'{RecalculationSkips.AuditEntityType}' " +
            $"AND Operation = N'{(closedForInput ? RecalculationSkips.AuditRecalculatedAfterInputClosed : RecalculationSkips.AuditRecalculatedAfterSubmission)}' " +
            $"AND CorrelationId = N'{RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, world.PeriodKey)}'");
}
