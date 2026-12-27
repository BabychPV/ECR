using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F187: a project leaves a version and comes back to it, and a column was renamed on the way. The kept renames say nothing about the return, so the
/// number a person typed was taken for one of another column, and the next load of the source replaced it.
/// </summary>
/// <remarks>
/// Real moves over HTTP and the real materialization. Version 1 has C2, version 2 has C2X, version 3 has both. A rename counts only for a code the other
/// version does not have, and may not lead into a column the present version has too: from 1 to 3, and from 3 on, no rename is possible.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private const int ReturnMonth = 209909;

    /// <param name="typedOnReturn">
    /// <c>true</c>: the number is typed into C2 of 3, 3 to 1 by the codes, 1 to 2 renames C2 to C2X, back to 3 by the codes: it stands in C2X, and the entry
    /// names C2, another column of the version of today.
    /// <c>false</c>: 1 to 2 renames C2 to C2X and 2 to 1 renames it back, 1 to 3 by the codes, the number is typed into C2 there, back to 1 by the codes: it
    /// stands in C2, and the renames know of version 2 only.
    /// </param>
    /// <param name="origin">Who wrote it.</param>
    /// <param name="expected">42 - the number of the person stays; 12 - the source writes.</param>
    /// <param name="gap">
    /// A server of the version before made the move 3 to 1. No rename was made until then, so the path is known all the same: a column was known by its code.
    /// </param>
    /// <remarks>Mutations: write no record of the move; do not ask for the path when all entries name the version of today (the second history).</remarks>
    [Theory]
    [InlineData(false, Person, 42)]
    [InlineData(true, Person, 42)]
    [InlineData(false, Source, 12)]
    [InlineData(true, Source, 12)]
    [InlineData(true, Person, 42, true)]
    [InlineData(true, Source, 12, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public Task A_typed_number_stays_when_the_project_comes_back_to_a_version(bool typedOnReturn, string origin, int expected, bool gap = false)
        => ReturnedAsync(typedOnReturn, origin, isOldServer: move => gap && move == 1, async r =>
        {
            var preview = await r.LastMoveAsync(true).ConfigureAwait(false);
            await r.LastMoveAsync(false).ConfigureAwait(false);
            Assert.Equal(r.Column, await MappingColumnAsync(r.MapId).ConfigureAwait(false));
            await using (var before = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                Assert.Equal(42m, await SingleNumberAsync(before, ReturnMonth, r.S.Doc.RowIds[0], r.Column).ConfigureAwait(false));
            }

            await MaterializeAsync(r.App, r.S, r.EntityId).ConfigureAwait(false);

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal((decimal?)expected, await SingleNumberAsync(after, ReturnMonth, r.S.Doc.RowIds[0], r.Column).ConfigureAwait(false));

            // "Where this value comes from" says the same, and the preview had no reason to warn.
            var table = await after.ColumnDefs.Where(c => c.Id == r.Column).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
            var last = await new CellSourceStore(after, Substitute.For<IUnitCatalog>())
                .LastWriteAsync(r.S.Doc.DocumentId, table, r.RowKey, r.Column, [ReturnMonth], CancellationToken.None).ConfigureAwait(false);
            Assert.Equal(origin, last?.Origin);
            AssertNothingNamed(preview);
        });

    /// <summary>
    /// A server of the version before writes one of the moves: the path has a gap, and what lies before it is judged as it always was - the preview of
    /// the next move names the column.
    /// </summary>
    /// <param name="all">That server made all moves, not only the one with the rename.</param>
    /// <remarks>Mutation: call the path known without looking whether the last record ends where the project is, and how many renames there are - nothing is named.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public Task A_move_without_a_record_leaves_the_rule_as_it_was(bool all)
        => ReturnedAsync(typedOnReturn: true, Person, isOldServer: move => move == 2 || all, async r =>
        {
            var report = await r.LastMoveAsync(true).ConfigureAwait(false);
            Assert.Equal(TypedWarning, Assert.Single(report.GetProperty("warnings").EnumerateArray()).GetProperty("code").GetString());
            Assert.Equal(TypedKind, report.GetProperty("items")[0].GetProperty("kind").GetString());
        });

    /// <summary>The record of a move is written with the move: a move that fails leaves none, and the repeated one leaves one.</summary>
    /// <remarks>Mutation: write the record in a transaction of its own.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public async Task A_move_that_fails_leaves_no_record_of_the_path()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed).ConfigureAwait(true);
        var server = new PathlessAuditWriter.Server(isOld: false) { FailsAfterPath = true };
        using var app = new EcrApiFactory(sql) { ExtraServices = server.Install };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var failed = await PostWithRenamesAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(0, await PathRecordsAsync(s).ConfigureAwait(true));

        server.FailsAfterPath = false;
        var done = await PostWithRenamesAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        Assert.True(done.StatusCode == HttpStatusCode.OK, $"{done.StatusCode}: {app.ErrorsText}");
        Assert.Equal(1, await PathRecordsAsync(s).ConfigureAwait(true));
    }

    /// <summary>The project stands before its last move. The number is in <c>Before</c> now and in <c>Column</c> after it.</summary>
    private sealed record Returning(
        EcrApiFactory App, Scenario S, int MapId, int EntityId, string RowKey, int Before, int Column, Func<bool, Task<JsonElement>> LastMoveAsync);

    private async Task ReturnedAsync(
        bool typedOnReturn, string origin, Func<int, bool> isOldServer, Func<Returning, Task> then, Func<EcrDbContext, Scenario, Task>? arrange = null)
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: ReturnMonth).ConfigureAwait(false);
        await OpenForEditingAsync(s).ConfigureAwait(false);
        var (rowKey, _) = await AuditBeforeTransferAsync(s, DateTime.UtcNow.AddHours(-4)).ConfigureAwait(false);
        var mapId = await AddMappingAsync(s.Doc.ColumnDefIds[1], rowKey: rowKey).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(false);
        var third = await ThirdVersionAsync(db, s, renamedAgain: false).ConfigureAwait(false);

        // The source wrote after the person, so only what is written below can hold the cell.
        await JournalNowAsync(s.Doc.ColumnDefIds[1], Source).ConfigureAwait(false);
        var toThird = s with { TargetVersionId = third.Version };
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId };
        var there = RenameOf(s, $"C2_{s.Tag}", $"C2X_{s.Tag}");
        var entityId = await CollectedAsync(db, s, mapId, ReturnMonth).ConfigureAwait(false);
        var server = new PathlessAuditWriter.Server(isOld: false);
        if (arrange is not null)
        {
            await arrange(db, s).ConfigureAwait(false);
        }

        try
        {
            using var app = new EcrApiFactory(sql) { ExtraServices = server.Install };
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
            if (typedOnReturn)
            {
                await MovedAsync(0, toThird, null).ConfigureAwait(false);
                await JournalNowAsync(third.New, origin).ConfigureAwait(false);
                await MovedAsync(1, back, null).ConfigureAwait(false);
                await MovedAsync(2, s, there).ConfigureAwait(false);
            }
            else
            {
                await MovedAsync(0, s, there).ConfigureAwait(false);
                await MovedAsync(1, back, RenameOf(s, $"C2X_{s.Tag}", $"C2_{s.Tag}")).ConfigureAwait(false);
                await MovedAsync(2, toThird, null).ConfigureAwait(false);
                await JournalNowAsync(third.New, origin).ConfigureAwait(false);
            }

            server.IsOld = false;
            var (before, after, last) = typedOnReturn
                ? (s.TargetColumns["C2"], third.Column, toThird)
                : (third.New, s.Doc.ColumnDefIds[1], back);
            await then(new Returning(app, s, mapId, entityId, rowKey, before, after, dryRun => ReportAsync(client, last, dryRun, null)))
                .ConfigureAwait(false);

            Task MovedAsync(int number, Scenario to, object[]? renames)
            {
                server.IsOld = isOldServer(number);
                return ReportAsync(client, to, dryRun: false, renames);
            }
        }
        finally
        {
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(false);
        }

        Task<int> JournalNowAsync(int column, string by)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({DateTime.UtcNow}, {ReturnMonth}, {s.Doc.DocumentId}, {s.Doc.RowIds[0]}, {rowKey}, {column}, N'41', N'42', {s.UserId}, {by}, 0, 0)
                """);
    }

    private async Task<int> PathRecordsAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM aud.StructureChange WHERE EntityType = {PathlessAuditWriter.PathType} AND EntityId = {s.Doc.ProjectId}")
            .SingleAsync().ConfigureAwait(false);
    }
}
