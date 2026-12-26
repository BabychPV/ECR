// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.TypedNumberNewBinding.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A person typed a number into a cell that no source fills; the new version of the template binds the same cell to PI. A number that was there before a
/// binding stays (<c>CreateCellBindingHandler</c> marks it as manual), and a move to a version with the binding must not lose it either.
/// </summary>
/// <remarks>The real move over HTTP and the real materialization. Only the mark of a manual value holds a bound cell; the move sets none.</remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task A_typed_number_stays_when_the_new_version_binds_its_cell_to_the_source()
    {
        const int September = 209909;
        var y = await ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        int? entityId = null;
        try
        {
            var row = y.Row1ByPeriod[September];
            var typedInto = y.Doc.MonthColumnDefIds[8];
            var mapId = await AddMappingAsync(y.TargetM9).ConfigureAwait(true);
            await using (var db = y.Builder.CreateContext())
            {
                entityId = await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(true);
                db.CellSourceBindings.Add(CellSourceBinding.Create(
                    mapId, y.TargetTableDefId, y.TargetM9, y.Row1Key, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
                    allowManualOverride: true, y.UserId, DateTime.UtcNow));
                await db.SaveChangesAsync().ConfigureAwait(true);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                    VALUES ({DateTime.UtcNow.AddHours(-2)}, {September}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {typedInto}, NULL, N'9', {y.UserId},
                            N'UserEdit', 0, 0)
                    """).ConfigureAwait(true);
            }

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var moved = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            await using (var db = y.Builder.CreateContext())
            {
                Assert.Equal(9m, await SingleNumberAsync(db, September, row, y.TargetM9).ConfigureAwait(true));
            }

            var task = await CollectedForBoundCellAsync(y, entityId.Value, September).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // the cache of migration markers
            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                    .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
            }

            await using var after = y.Builder.CreateContext();
            Assert.Equal(9m, await SingleNumberAsync(after, September, row, y.TargetM9).ConfigureAwait(true));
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

    /// <summary>The month is open, and the source has 5 and 7 for it.</summary>
    /// <returns>The task that writes them into the document.</returns>
    private static async Task<MaterializeTask> CollectedForBoundCellAsync(YearScenario y, int entityId, int month)
    {
        await using var db = y.Builder.CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.FirstAsync(p => p.Id == y.Doc.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == y.Doc.ProjectId && p.PeriodKeyValue == month).ConfigureAwait(false);
        period.RecomputeBoundaries(policy, AtyrauZone);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // The scenario closes its months, and a closed one opens only with a reason: the state is set directly.
        await db.Periods.Where(p => p.ProjectId == y.Doc.ProjectId && p.PeriodKeyValue == month)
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

        var row = y.Row1ByPeriod[month];
        var instance = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == month && r.Id == row).Select(r => r.TableInstanceId)
            .SingleAsync().ConfigureAwait(false);
        return new MaterializeTask(
            entityId, y.Doc.ProjectId, y.Doc.DocumentId, instance, month, from.AddDays(-1), from.AddMonths(1).AddDays(1));
    }
}
