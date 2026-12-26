// tests/Ecr.Api.Tests/TypedNumberAfterMoveTests.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

/// <summary>
/// A number a person typed into the column F of March stands in F_M03 after the move from "a copy for each month" to the year with months in columns. The
/// next load of the source has to leave it there: nobody has cleared it.
/// </summary>
/// <remarks>
/// The real move over HTTP and the real materialization. The journal keeps the id of the column F, and the load knows an entry by the code of its column.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class TypedNumberAfterMoveTests(SqlServerFixture sql)
{
    /// <summary>The scenario of a move to a year layout and its application.</summary>
    private readonly DocumentVersionMigrationTests _move = new(sql);

    /// <param name="way">
    /// What happens beside the number typed in March. <c>cut</c>: the event of the move is kept, but its text ends in the middle, so nobody knows any more
    /// where the months went. <c>source</c>: the source had written into the cell after the person. <c>cleared</c>: the person had emptied it again.
    /// <c>after</c>: he empties it before the move and types 42 after it.
    /// </param>
    /// <param name="expected">What the cell holds after the load; the source has 12.</param>
    /// <param name="origin">Who wrote it, as the screen says.</param>
    /// <remarks>Mutations: do not read the map of the move - 12 instead of 42; answer nothing when there is no map - 12 in the case <c>cut</c>.</remarks>
    [Theory]
    [InlineData("", 42, Person)]
    [InlineData("cut", 42, Person)]
    [InlineData("source", 12, "Integration")]
    [InlineData("cleared", 12, "Integration")]
    [InlineData("after", 42, Person)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Task", "LAND-YEAR-L3")]
    public async Task A_number_typed_in_March_stays_when_the_source_is_collected_after_the_move_to_the_year_layout(
        string way, int expected, string origin)
    {
        const int March = 209903;
        var y = await _move.ArrangeYearAsync(targetMonths: 12, EnteredByMonth).ConfigureAwait(true);
        int? entityId = null;
        try
        {
            var row = y.Row1ByPeriod[March];
            var column = y.TargetFMonths[3];
            await TypedInMarchAsync(y, row).ConfigureAwait(true);
            if (way == "source")
            {
                await WrittenAsync(y, row, y.SourceF, "Integration", "42", hoursAgo: 1).ConfigureAwait(true);
            }
            else if (way is "cleared" or "after")
            {
                await WrittenAsync(y, row, y.SourceF, Person, null, hoursAgo: 1).ConfigureAwait(true);
                await using var db = y.Builder.CreateContext();
                await db.CellValues.Where(c => c.PeriodKeyValue == March && c.TableRowId == row && c.ColumnDefId == y.SourceF).ExecuteDeleteAsync().ConfigureAwait(true);
            }

            using var app = _move.CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var moved = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            await using (var db = y.Builder.CreateContext())
            {
                if (way == "after")
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(new PeriodKey(March), row, column), y.TargetTableDefId, new CellValueData { ValueNumeric = 42m }));
                    await db.SaveChangesAsync().ConfigureAwait(true);
                    await WrittenAsync(y, row, column, Person, "42", hoursAgo: 0).ConfigureAwait(true);
                }

                // An emptied cell has no line at all, neither before the move nor after it.
                decimal?[] stands = way == "cleared" ? [] : [42m];
                Assert.Equal(
                    stands,
                    await db.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == March && c.TableRowId == row && c.ColumnDefId == column)
                        .Select(c => c.ValueNumeric).ToListAsync().ConfigureAwait(true));
            }

            if (way == "cut")
            {
                await using var db = y.Builder.CreateContext();
                var cut = await db.Database.ExecuteSqlAsync($"""
                    SET XACT_ABORT ON;
                    SET NOCOUNT ON;
                    BEGIN TRAN;
                    DISABLE TRIGGER ALL ON aud.SecurityEvent;
                    SET NOCOUNT OFF;
                    UPDATE aud.SecurityEvent SET DetailsJson = LEFT(DetailsJson, 60)
                     WHERE EventType = N'DocumentVersionMigrated' AND ChangedByUserId = {y.UserId};
                    SET NOCOUNT ON;
                    ENABLE TRIGGER ALL ON aud.SecurityEvent;
                    COMMIT;
                    """).ConfigureAwait(true);
                Assert.Equal(1, cut);
            }

            // The source of the month is connected to the column of the month: the one of F has no place in the new version.
            var mapId = await _move.AddMappingAsync(column, rowKey: y.Row1Key).ConfigureAwait(true);
            await using (var db = y.Builder.CreateContext())
            {
                entityId = await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(true);
            }

            var task = await CollectedInAsync(y, entityId.Value, March).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // the cache of migration markers
            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                    .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
            }

            await using var after = y.Builder.CreateContext();
            Assert.Equal((decimal?)expected, await SingleNumberAsync(after, March, row, column).ConfigureAwait(true));

            // The screen says the same: a person typed it, or the source wrote it.
            using var reader = app.Services.CreateScope();
            var last = await reader.ServiceProvider.GetRequiredService<Ecr.Application.Integration.RawData.ICellSourceStore>()
                .LastWriteAsync(y.Doc.DocumentId, y.TargetTableDefId, y.Row1Key, column, [March], CancellationToken.None).ConfigureAwait(true);
            Assert.Equal(origin, last?.Origin);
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

    private static async Task WrittenAsync(YearScenario y, long row, int column, string origin, string? value, int hoursAgo)
    {
        const int March = 209903;
        await using var db = y.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({DateTime.UtcNow.AddHours(-hoursAgo)}, {March}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {column}, N'41', {value}, {y.UserId}, {origin}, 0, 0)
            """).ConfigureAwait(false);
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
            VALUES ({DateTime.UtcNow.AddHours(-2)}, {March}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {y.SourceF}, N'30', N'42', {y.UserId}, {Person}, 0, 0)
            """).ConfigureAwait(false);
    }

    /// <summary>The month is open, and the source has 5 and 7 for it.</summary>
    /// <returns>The task that writes them into the document.</returns>
    private static async Task<MaterializeTask> CollectedInAsync(YearScenario y, int entityId, int month)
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
