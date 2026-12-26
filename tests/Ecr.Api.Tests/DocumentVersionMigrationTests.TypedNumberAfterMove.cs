// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.TypedNumberAfterMove.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A number a person typed stays when the source is collected again, also after the project has been moved to a version of the template where the
/// column has another code. The journal keeps the id of the column the number was typed into.
/// </summary>
/// <remarks>
/// The real move over HTTP and the real materialization. Mutation: in <c>IntegrationCellPatcher</c> take the code of the journal's column as it is -
/// the renamed column gets the 12 of the source, and the 42 of the person is gone.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Theory(Skip = "TEMP")]
    [InlineData(null)]
    [InlineData(Target.AddsC4Only)]
    [InlineData(Target.ColumnRenamed)]
    [InlineData(Target.TableRenamed)]
    [InlineData(Target.TableAndColumnRenamed)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175-rest")]
    public async Task A_typed_number_stays_when_the_source_is_collected_after_a_move(Target? moveTo)
        => Assert.Equal(42m, await CollectAfterMoveAsync(moveTo, last: "UserEdit").ConfigureAwait(true));

    /// <summary>The last entry before the move is the source's own: the next collection writes as it does without a move.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(null)]
    [InlineData(Target.ColumnRenamed)]
    [InlineData(Target.TableRenamed)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175-rest")]
    public async Task A_number_of_the_source_is_written_again_after_a_move(Target? moveTo)
        => Assert.Equal(12m, await CollectAfterMoveAsync(moveTo, last: "Integration").ConfigureAwait(true));

    /// <summary>
    /// F183: another version has the column C2 and one that an obsolete rename, of which no project is known, leads into C2. Which of the two was C2 is not
    /// known, so a number a person typed into either is held; "where this value comes from" says that it was typed. Clearing the cell gives it back.
    /// </summary>
    /// <remarks>
    /// Mutations: let a doubtful column speak like a certain one in <c>IntegrationCellPatcher.CellsOfPeopleSql</c>, or drop <c>d</c> there and in
    /// <c>CellSourceStore.LastWriteLineageSql</c> - the later 9 of the source decides and the 42 is gone.
    /// </remarks>
    /// <param name="cleared">A person has emptied the cell since.</param>
    /// <param name="expected">What the cell holds after the source has been collected again.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false, 42)]
    [InlineData(true, 12)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_number_typed_into_a_column_that_may_be_this_one_is_held_until_the_cell_is_cleared(bool cleared, int expected)
    {
        const int Month = 209909;
        var s = await ArrangeAsync(Target.AddsC4Only, extraPermission: "Document.View", periodKey: Month).ConfigureAwait(true);
        await OpenForEditingAsync(s).ConfigureAwait(true);
        var (rowKey, _) = await AuditBeforeTransferAsync(s, DateTime.UtcNow.AddHours(-5)).ConfigureAwait(true);
        var column = s.Doc.ColumnDefIds[1];
        var mapId = await AddMappingAsync(column, rowKey: rowKey).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var same = s.TargetColumns["C2"];
        var table = await db.ColumnDefs.Where(c => c.Id == same).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(true);
        var renamed = new Domain.Entities.Configuration.ColumnDef(
            table, Domain.ValueObjects.EcrCode.Create($"C2OLD_{s.Tag}"), Name("Renamed by nobody knows whom"), 9, CellDataType.Decimal);

        // A published version takes no new column.
        db.ColumnDefs.Add(renamed);
        SaveAsDraft(db, table);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({renamed.Id}, {column}, 1)").ConfigureAwait(true);
        await JournalAsync(column, Source, "41", hoursAgo: 4).ConfigureAwait(true);
        await JournalAsync(same, Person, "42", hoursAgo: 3).ConfigureAwait(true);
        await JournalAsync(renamed.Id, Source, "9", hoursAgo: 2).ConfigureAwait(true);
        if (cleared)
        {
            await JournalAsync(column, Person, null, hoursAgo: 1).ConfigureAwait(true);
        }

        var entityId = await CollectedAsync(db, s, mapId, Month).ConfigureAwait(true);
        try
        {
            using var app = new EcrApiFactory(sql);
            var last = await new CellSourceStore(db, Substitute.For<IUnitCatalog>())
                .LastWriteAsync(s.Doc.DocumentId, s.Doc.TableDefId, rowKey, column, [Month], CancellationToken.None).ConfigureAwait(true);
            Assert.Equal((Person, cleared ? null : "42"), (last?.Origin, last?.NewValue));

            await MaterializeAsync(app, s, entityId).ConfigureAwait(true);

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal((decimal?)expected, await SingleNumberAsync(after, Month, s.Doc.RowIds[0], column).ConfigureAwait(true));
        }
        finally
        {
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        Task<int> JournalAsync(int into, string origin, string? value, int hoursAgo)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({DateTime.UtcNow.AddHours(-hoursAgo)}, {Month}, {s.Doc.DocumentId}, {s.Doc.RowIds[0]}, {rowKey}, {into}, N'40', {value},
                        {s.UserId}, {origin}, 0, 0)
                """);
    }

    /// <summary>C2 of the first row holds 42; its last entry has the given origin. Then the move, then 5 + 7 from the source.</summary>
    /// <returns>What the cell holds in the end.</returns>
    private async Task<decimal?> CollectAfterMoveAsync(Target? moveTo, string last)
    {
        const int Month = 209909;
        var s = await ArrangeAsync(moveTo ?? Target.AddsC4Only, extraPermission: "Document.View", periodKey: Month).ConfigureAwait(false);
        await OpenForEditingAsync(s).ConfigureAwait(false);
        var (rowKey, _) = await AuditBeforeTransferAsync(s, DateTime.UtcNow.AddHours(-2)).ConfigureAwait(false);
        var mapId = await AddMappingAsync(s.Doc.ColumnDefIds[1], rowKey: rowKey).ConfigureAwait(false);

        int entityId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            if (last != "UserEdit")
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                    VALUES ({DateTime.UtcNow.AddHours(-1)}, {Month}, {s.Doc.DocumentId}, {s.Doc.RowIds[0]}, {rowKey}, {s.Doc.ColumnDefIds[1]}, N'41', N'42',
                            {s.UserId}, {last}, 0, 0)
                    """).ConfigureAwait(false);
            }

            entityId = await CollectedAsync(db, s, mapId, Month).ConfigureAwait(false);
        }

        try
        {
            using var app = new EcrApiFactory(sql);
            var column = s.Doc.ColumnDefIds[1];
            if (moveTo is { } target)
            {
                using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
                var moved = await PostWithRenamesAsync(client, s, dryRun: false, RenamesOf(target, s)).ConfigureAwait(false);
                var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
                column = s.TargetColumns["C2"];
                Assert.Equal(column, await MappingColumnAsync(mapId).ConfigureAwait(false));
            }

            await MaterializeAsync(app, s, entityId).ConfigureAwait(false);

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            return await SingleNumberAsync(after, Month, s.Doc.RowIds[0], column).ConfigureAwait(false);
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The source has 5 and 7 for the month.</summary>
    /// <returns>The source entity of the mapping.</returns>
    private static async Task<int> CollectedAsync(EcrDbContext db, Scenario s, int mapId, int month)
    {
        var entityId = await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(false);
        var start = await db.Periods.AsNoTracking().Where(p => p.ProjectId == s.Doc.ProjectId && p.PeriodKeyValue == month)
            .Select(p => p.PeriodStart).SingleAsync().ConfigureAwait(false);
        var from = start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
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
        return entityId;
    }

    private static async Task MaterializeAsync(EcrApiFactory app, Scenario s, int entityId)
    {
        var task = Assert.Single(await TargetsAsync(app, s.Doc.ProjectId).ConfigureAwait(false), t => t.SourceEntityId == entityId);
        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private static object[]? RenamesOf(Target target, Scenario s) => target switch
    {
        Target.ColumnRenamed => ColumnOnlyRenames(s),
        Target.TableRenamed => Renames(s),
        Target.TableAndColumnRenamed => new object[]
        {
            new
            {
                fromTableCode = s.SourceTableCode,
                toTableCode = s.TargetTableCode,
                sheetCode = (string?)null,
                columns = new[] { new { fromColumnCode = $"C2_{s.Tag}", toColumnCode = $"C2X_{s.Tag}" } },
            },
        },
        _ => null,
    };
}
