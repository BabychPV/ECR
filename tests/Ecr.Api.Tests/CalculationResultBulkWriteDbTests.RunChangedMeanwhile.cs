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

    /// <summary>
    /// The same inside a job, as it really is: each methodology writes through a store and a connection of its own, the second one takes the
    /// month of the run from the cache of the job, and the switch is made by a store that has written nothing but knows the run from its start.
    /// </summary>
    /// <param name="change">What happens to the run between the two methodologies; {1} is a run started later.</param>
    /// <param name="replaced">The later run has become the current one.</param>
    [Theory]
    [InlineData("UPDATE calc.CalculationRun SET Status = N'Failed' WHERE Id = {0}", false)]
    [InlineData("UPDATE calc.CalculationRun SET PeriodKey = PeriodKey - 1 WHERE Id = {0}", false)]
    [InlineData(
        "UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {0}; UPDATE calc.CalculationRun SET Status = N'Current' WHERE Id = {1}",
        true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_run_kept_in_the_cache_of_the_job_and_changed_meanwhile_does_not_become_current(string change, bool replaced)
    {
        var f = await ArrangeAsync();
        var run = await StartRunAsync(f);
        var later = await StartRunAsync(f);
        using var job = CalculationJobCache.Begin(f.DocumentId);
        await using var db = f.Builder.CreateContext();
        _ = await db.CalculationRuns.SingleAsync(r => r.Id == run);
        await WriteThroughOwnStoreAsync(f, run, "R1");
        await using (var other = f.Builder.CreateContext())
        {
            Assert.NotEqual(0, await other.Database.ExecuteSqlRawAsync(change, run, later));
        }

        await WriteThroughOwnStoreAsync(f, run, "R2");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new CalculationResultStore(db, new TestClock(Now)).SwitchCurrentRunAsync(run, "{}", CancellationToken.None));

        await using var check = f.Builder.CreateContext();
        long[] expected = replaced ? [later] : [];
        Assert.Equal(
            expected,
            await check.CalculationRuns.AsNoTracking()
                .Where(r => r.ProjectId == f.ProjectId && r.Status == CalculationRun.CurrentStatus)
                .Select(r => r.Id)
                .ToArrayAsync());
    }

    /// <summary>
    /// One job writes two runs of two documents, each in a month of its own: what is kept of the first run is not used for the second,
    /// neither by the stores of the methodologies nor by one store that writes both.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_job_of_two_documents_writes_each_run_into_its_own_month()
    {
        var first = await ArrangeAsync();
        var second = await ArrangeAsync() with { PeriodKey = first.PeriodKey + 1 };
        var (firstRun, secondRun) = (await StartRunAsync(first), await StartRunAsync(second));
        using var job = CalculationJobCache.Begin();
        await WriteThroughOwnStoreAsync(first, firstRun, "R1");
        await WriteThroughOwnStoreAsync(second, secondRun, "R1");
        await using (var db = first.Builder.CreateContext())
        {
            var store = new CalculationResultStore(db, new TestClock(Now));
            await store.WriteResultsAsync(firstRun, [One(first, "R2")], CancellationToken.None);
            await store.WriteResultsAsync(secondRun, [One(second, "R2")], CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var check = first.Builder.CreateContext();
        foreach (var (f, run) in new[] { (first, firstRun), (second, secondRun) })
        {
            var written = await check.CalculationResults.AsNoTracking()
                .Where(r => r.CalculationRunId == run)
                .Select(r => new { r.PeriodKey, r.DocumentId })
                .ToListAsync();
            Assert.Equal(2, written.Count);
            Assert.All(written, r => Assert.Equal((f.PeriodKey, (long?)f.DocumentId), (r.PeriodKey, (long?)r.DocumentId)));
        }
    }

    /// <summary>As a methodology of a job writes: a context and a store of its own.</summary>
    private static async Task WriteThroughOwnStoreAsync(Fixture f, long run, string row)
    {
        await using var db = f.Builder.CreateContext();
        await new CalculationResultStore(db, new TestClock(Now)).WriteResultsAsync(run, [One(f, row)], CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private static CalculationOutput One(Fixture f, string row)
        => new(f.DocumentId, row, [new CalculationOutputValue(f.VersionId, null, "A", 1m, f.UnitId)], []);
}
