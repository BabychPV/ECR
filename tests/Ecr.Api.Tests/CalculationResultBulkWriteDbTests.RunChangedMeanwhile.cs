using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>F88: the store asks for the row of the run it writes once. What somebody else changes in that row afterwards still counts.</content>
public sealed partial class CalculationResultBulkWriteDbTests
{
    /// <summary>
    /// Between two methodologies of a run somebody else closes the run, moves it to another month or removes it. The run does not become
    /// the current one with what it has written, and the run that was current stays so.
    /// </summary>
    /// <param name="change">What happens to the run meanwhile.</param>
    /// <param name="refusedByWriting">The next results are refused already; otherwise the switch refuses.</param>
    [Theory]
    [InlineData("UPDATE calc.CalculationRun SET Status = N'Failed' WHERE Id = {0}", false)]
    [InlineData("UPDATE calc.CalculationRun SET PeriodKey = PeriodKey - 1 WHERE Id = {0}", false)]
    [InlineData("DELETE FROM calc.CalculationResult WHERE CalculationRunId = {0}; DELETE FROM calc.CalculationRun WHERE Id = {0}", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_run_changed_by_somebody_else_between_two_writes_does_not_become_current(string change, bool refusedByWriting)
    {
        var f = await ArrangeAsync();
        var before = await StartRunAsync(f);
        await using (var first = f.Builder.CreateContext())
        {
            await new CalculationResultStore(first, new TestClock(Now)).SwitchCurrentRunAsync(before, "{}", CancellationToken.None);
            await first.SaveChangesAsync();
        }

        var run = await StartRunAsync(f);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Now));
        await store.WriteResultsAsync(run, [One(f, "R1")], CancellationToken.None);
        await db.SaveChangesAsync();

        await using (var other = f.Builder.CreateContext())
        {
            Assert.NotEqual(0, await other.Database.ExecuteSqlRawAsync(change, run));
        }

        async Task WriteAsync()
        {
            await store.WriteResultsAsync(run, [One(f, "R2")], CancellationToken.None);
            await db.SaveChangesAsync();
        }

        if (refusedByWriting)
        {
            await Assert.ThrowsAsync<DbUpdateException>(WriteAsync);
        }
        else
        {
            await WriteAsync();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SwitchCurrentRunAsync(run, "{}", CancellationToken.None));

        await using var check = f.Builder.CreateContext();
        var current = await check.CalculationRuns.AsNoTracking()
            .Where(r => r.ProjectId == f.ProjectId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.Id)
            .ToListAsync();
        Assert.Equal(before, Assert.Single(current));
    }

    private static CalculationOutput One(Fixture f, string row)
        => new(f.DocumentId, row, [new CalculationOutputValue(f.VersionId, null, "A", 1m, f.UnitId)], []);
}
