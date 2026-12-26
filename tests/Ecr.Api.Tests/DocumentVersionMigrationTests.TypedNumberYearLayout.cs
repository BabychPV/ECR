// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.TypedNumberYearLayout.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A number a person typed into the column F of March stands in F_M03 after the move from "a copy for each month" to the year with months in columns. The
/// next load of the source has to leave it there: nobody has cleared it.
/// </summary>
/// <remarks>
/// The real move over HTTP and the real materialization. The journal keeps the id of the column F, and the load knows an entry by the code of its column.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Task", "LAND-YEAR-L3")]
    public async Task A_number_typed_in_March_stays_when_the_source_is_collected_after_the_move_to_the_year_layout()
    {
        const int March = 209903;
        var y = await ArrangeYearAsync(targetMonths: 12, EnteredByMonth).ConfigureAwait(true);
        int? entityId = null;
        try
        {
            var row = y.Row1ByPeriod[March];
            var column = y.TargetFMonths[3];
            await TypedInMarchAsync(y, row).ConfigureAwait(true);

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var moved = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            await using (var db = y.Builder.CreateContext())
            {
                Assert.Equal(42m, await SingleNumberAsync(db, March, row, column).ConfigureAwait(true));
            }

            // The source of the month is connected to the column of the month: the one of F has no place in the new version.
            var mapId = await AddMappingAsync(column, rowKey: y.Row1Key).ConfigureAwait(true);
            await using (var db = y.Builder.CreateContext())
            {
                entityId = await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(true);
            }

            var task = await CollectedInMarchAsync(y, entityId.Value).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // the cache of migration markers
            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                    .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
            }

            await using var after = y.Builder.CreateContext();
            Assert.Equal(42m, await SingleNumberAsync(after, March, row, column).ConfigureAwait(true));
        }
        finally
        {
            if (entityId is { } collected)
            {
                await using var db = y.Builder.CreateContext();
                await db.RawDataPoints.Where(p => p.SourceEntityId == collected).ExecuteDeleteAsync().ConfigureAwait(true);
            }

            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>The columns F_M01..F_M12 of the new version are entered, not calculated.</summary>
    private static void EnteredByMonth(EcrDbContext db, int versionId)
    {
        foreach (var column in db.ColumnDefs.Local.Where(c => c.IsMonthColumn && c.DataType == CellDataType.Formula).ToList())
        {
            db.Entry(column).Property(c => c.DataType).CurrentValue = CellDataType.Decimal;
        }

        db.FormulaDefs.RemoveRange(db.FormulaDefs.Local.ToList());
    }

    /// <summary>F of the old version is entered too, and the last entry of its cell in March is a 42 of a person.</summary>
    private static async Task TypedInMarchAsync(YearScenario y, long row)
    {
        const int March = 209903;
        await using var db = y.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Decimal} WHERE Id = {y.SourceF}").ConfigureAwait(false);
        await db.CellFormulaOverrides.Where(o => o.ColumnDefId == y.SourceF).ExecuteDeleteAsync().ConfigureAwait(false);
        await db.CellValues.Where(c => c.ColumnDefId == y.SourceF)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.IsCalculated, false)).ConfigureAwait(false);
        await db.CellValues.Where(c => c.PeriodKeyValue == March && c.TableRowId == row && c.ColumnDefId == y.SourceF)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ValueNumeric, 42m)).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({DateTime.UtcNow.AddHours(-2)}, {March}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {y.SourceF}, N'30', N'42', {y.UserId}, {"UserEdit"}, 0, 0)
            """).ConfigureAwait(false);
    }

    /// <summary>March is open, and the source has 5 and 7 for it.</summary>
    /// <returns>The task that writes them into the document.</returns>
    private static async Task<MaterializeTask> CollectedInMarchAsync(YearScenario y, int entityId)
    {
        const int March = 209903;
        await using var db = y.Builder.CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.FirstAsync(p => p.Id == y.Doc.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == y.Doc.ProjectId && p.PeriodKeyValue == March).ConfigureAwait(false);
        period.RecomputeBoundaries(policy, AtyrauZone);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // The scenario closes its months, and a closed one opens only with a reason: the state is set directly.
        await db.Periods.Where(p => p.ProjectId == y.Doc.ProjectId && p.PeriodKeyValue == March)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.State, PeriodState.Open)).ConfigureAwait(false);

        var from = period.PeriodStart.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var store = new CollectionStore(db, new TestClock(CollectionTo));
        var run = await store.StartRunAsync(entityId, from.AddDays(-1), CollectionTo, false, null, CancellationToken.None).ConfigureAwait(false);
        await store.UpsertRawPointsAsync(
                run,
                entityId,
                [
                    new SourceDataPoint("Value", from.AddDays(10), 5m, null, null, "Good"),
                    new SourceDataPoint("Value", from.AddDays(11), 7m, null, null, "Good"),
                ],
                CancellationToken.None)
            .ConfigureAwait(false);

        var row = y.Row1ByPeriod[March];
        var instance = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == March && r.Id == row).Select(r => r.TableInstanceId)
            .SingleAsync().ConfigureAwait(false);
        return new MaterializeTask(
            entityId, y.Doc.ProjectId, y.Doc.DocumentId, instance, March, from.AddDays(-1), from.AddMonths(1).AddDays(1));
    }
}
