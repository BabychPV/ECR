using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-stale-on-row-delete (review HIGH): a row removed by the full event reconciliation (hard delete of the row and its
/// cells) makes the current results of the document x period stale until the next successful run - the removal is
/// journalled in <c>aud.RowChange</c> (Deleted, Integration), so the stale predicate and the submit gate see it.
/// </summary>
/// <remarks>
/// Timestamps are explicit, with no sleeps: the sync writes its cells through the patcher with the system clock, so the
/// runs and the removal are placed one hour past both the real time and the latest journal entry of the document
/// (run 1 &lt; removal &lt; run 2, a minute apart). Cell writes of the second sync land before run 1 and cannot make the
/// results stale on their own: only the journalled removal (job clock) can.
/// Mutation proof (local, not committed): drop the <c>INSERT INTO aud.RowChange</c> before the row delete in
/// <c>SourceEventSyncJob</c> - red.
/// </remarks>
public sealed partial class SourceEventSyncJobTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Row_removed_by_the_sync_makes_results_stale_until_the_next_run()
    {
        const int Period = 202601;
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("E1", Start, End), Ev("E2", Start.AddHours(1), End.AddHours(1)));
        await RunAsync(stand, source);

        await using var db = sql.CreateContext();
        var version = await StaleVersionAsync(db);
        try
        {
            var firstRun = (await LatestInputAsync(db, stand)).AddHours(1);
            var removal = firstRun.AddMinutes(1);
            await CurrentRunAsync(db, stand, version, Period, firstRun);
            Assert.False(await StaleAsync(db, stand, Period));

            // E1 is gone from the source: the full reconciliation hard-deletes its row.
            source.Result = new SourceEventResult([Ev("E2", Start.AddHours(1), End.AddHours(1))], false, null);
            await RunAsync(stand, source, to: Now, now: removal);
            Assert.Equal(["EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey));

            Assert.True(await StaleAsync(db, stand, Period));

            await CurrentRunAsync(db, stand, version, Period, removal.AddMinutes(1));
            Assert.False(await StaleAsync(db, stand, Period));
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {stand.ProjectId} AND Status = N'Current';");
        }
    }

    /// <summary>Both readers of the rule: the list/card predicate and the results panel / submit gate freshness.</summary>
    private static async Task<bool> StaleAsync(EcrDbContext db, Stand stand, int period)
    {
        var listed = await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == stand.DocumentId);
        var freshness = await new MethodologyStore(db).GetCalculationFreshnessAsync(stand.DocumentId, period, null, CancellationToken.None);
        Assert.Equal(listed, freshness.IsStale);
        return listed;
    }

    /// <summary>The later of the real time and the latest cell or row journal entry of the document.</summary>
    private static Task<DateTime> LatestInputAsync(EcrDbContext db, Stand stand)
        => db.Database.SqlQuery<DateTime>($"""
            SELECT MAX(v.At) AS Value
              FROM (VALUES (CAST(SYSUTCDATETIME() AS datetime2(3))),
                           ((SELECT MAX(cc.ChangedAt) FROM aud.CellChange AS cc WHERE cc.DocumentId = {stand.DocumentId})),
                           ((SELECT MAX(rc.ChangedAt) FROM aud.RowChange AS rc WHERE rc.DocumentId = {stand.DocumentId}))) AS v (At)
            """).SingleAsync();

    private static async Task<int> StaleVersionAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(
            EcrCode.Create($"SS_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        return version.Id;
    }

    /// <summary>A successful run of the period that started at <paramref name="startedAt"/>; the previous Current run is superseded.</summary>
    private static async Task CurrentRunAsync(EcrDbContext db, Stand stand, int versionId, int period, DateTime startedAt)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {stand.ProjectId} AND PeriodKey = {period} AND Status = N'Current';");
        var run = new CalculationRun(stand.ProjectId, period, triggeredByUserId: null, startedAt, stand.DocumentId);
        run.Complete("Succeeded", startedAt.AddSeconds(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {versionId},
                    {period}, {stand.DocumentId}, N'row-1', N'E_CO2', CAST(1 AS decimal(34,16)), {unitId})
            """);
    }
}
