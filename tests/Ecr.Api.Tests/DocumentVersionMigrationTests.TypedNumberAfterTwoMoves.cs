// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.TypedNumberAfterTwoMoves.cs
using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The first move renames the column. The third version has a NEW column under the old code: its entries are not entries of the renamed column, whoever
/// wrote them.
/// </summary>
/// <remarks>Two real moves over HTTP. Mutation: count the path of the source of a rename in all versions - the entries of the new column decide.</remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private const string Person = "UserEdit";
    private const string Source = "Integration";

    /// <param name="renamedAgain">The second move renames the column once more.</param>
    /// <param name="onSecond">Who writes the column on the second version; <c>null</c> - nobody, the 42 a person typed on the first one is the last.</param>
    /// <param name="intoNew">Who writes the new column under the old code on the third version.</param>
    /// <param name="expected">42 - the number of the person stays; 12 - the source writes.</param>
    [Theory]
    [InlineData(false, Person, Source, 42)]
    [InlineData(false, null, Source, 42)]
    [InlineData(false, Source, Person, 12)]
    [InlineData(true, null, null, 42)]
    [InlineData(true, null, Source, 42)]
    [InlineData(true, Source, Person, 12)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175-rest")]
    public async Task A_new_column_under_the_old_code_does_not_speak_for_the_renamed_one(bool renamedAgain, string? onSecond, string? intoNew, int expected)
    {
        const int Month = 209909;
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: Month).ConfigureAwait(true);
        await OpenForEditingAsync(s).ConfigureAwait(true);
        var (rowKey, _) = await AuditBeforeTransferAsync(s, DateTime.UtcNow.AddHours(-4)).ConfigureAwait(true);
        var mapId = await AddMappingAsync(s.Doc.ColumnDefIds[1], rowKey: rowKey).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var entityId = await CollectedAsync(db, s, mapId, Month).ConfigureAwait(true);
        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await MovedAsync(s, ColumnOnlyRenames(s)).ConfigureAwait(true);
            var column = s.TargetColumns["C2"];
            if (onSecond is not null)
            {
                await JournalAsync(column, onSecond, hoursAgo: 3).ConfigureAwait(true);
            }

            var third = await ThirdVersionAsync(db, s, renamedAgain).ConfigureAwait(true);
            await MovedAsync(s with { TargetVersionId = third.Version }, renamedAgain ? SecondRename() : null).ConfigureAwait(true);
            Assert.Equal(third.Column, await MappingColumnAsync(mapId).ConfigureAwait(true));
            if (intoNew is not null)
            {
                await JournalAsync(third.New, intoNew, hoursAgo: 2).ConfigureAwait(true);
            }

            await MaterializeAsync(app, s, entityId).ConfigureAwait(true);

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal((decimal?)expected, await SingleNumberAsync(after, Month, s.Doc.RowIds[0], third.Column).ConfigureAwait(true));

            async Task MovedAsync(Scenario to, object[]? renames)
            {
                var moved = await PostWithRenamesAsync(client, to, dryRun: false, renames).ConfigureAwait(false);
                var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            }
        }
        finally
        {
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        Task<int> JournalAsync(int column, string origin, int hoursAgo)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({DateTime.UtcNow.AddHours(-hoursAgo)}, {Month}, {s.Doc.DocumentId}, {s.Doc.RowIds[0]}, {rowKey}, {column}, N'41', N'42',
                        {s.UserId}, {origin}, 0, 0)
                """);

        object[] SecondRename() =>
        [
            new
            {
                fromTableCode = s.TargetTableCode,
                toTableCode = s.TargetTableCode,
                sheetCode = (string?)null,
                columns = new[] { new { fromColumnCode = $"C2X_{s.Tag}", toColumnCode = $"C2Y_{s.Tag}" } },
            },
        ];
    }

    /// <summary>The second version with a new column under the code the renamed one had on the first; published.</summary>
    /// <returns>The version, the renamed column there and the new one.</returns>
    private static async Task<(int Version, int Column, int New)> ThirdVersionAsync(EcrDbContext db, Scenario s, bool renamedAgain)
    {
        var now = new DateTime(2026, 1, 17, 9, 0, 0, DateTimeKind.Utc);
        var id = await new TemplateVersionStore(db)
            .CloneAsync(s.TargetVersionId, $"3.0.0.{s.Tag}", 1, now, CancellationToken.None).ConfigureAwait(false);
        var code = $"C2X_{s.Tag}";
        var column = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Code == code && db.TableDefs.Any(t => t.Id == c.TableDefId && db.SheetDefs.Any(x => x.Id == t.SheetDefId && x.TemplateVersionId == id)))
            .Select(c => new { c.Id, c.TableDefId })
            .SingleAsync().ConfigureAwait(false);
        if (renamedAgain)
        {
            var again = $"C2Y_{s.Tag}";
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET Code = {again} WHERE Id = {column.Id}").ConfigureAwait(false));
        }

        var added = new ColumnDef(column.TableDefId, EcrCode.Create($"C2_{s.Tag}"), Name("New under the old code"), 9, CellDataType.Decimal);
        db.ColumnDefs.Add(added);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == id).ConfigureAwait(false);
        version.Publish(1, now);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (id, column.Id, added.Id);
    }
}
