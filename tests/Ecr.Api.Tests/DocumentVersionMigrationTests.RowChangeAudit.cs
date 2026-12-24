// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.RowChangeAudit.cs
using System.Net;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-stale-on-row-delete (coordinator item 2): the version migration journals the document rows it removes
/// (<c>IsDeleted = 1</c>, the row has no place in the target version) when the current run has a result of the row, and the anchor rows it restores
/// (<c>IsDeleted = 0</c>, year layout) in <c>aud.RowChange</c>, in the same transaction as the row write. The journal
/// is what makes the current results of the document x period stale until the next recalculation
/// (<c>StaleInputChanges.Journal</c>).
/// </summary>
/// <remarks>
/// Mutation proof (local, not committed): drop the <c>INSERT aud.RowChange</c> after either row write in
/// <c>DocumentVersionMigrationStore</c> - the matching test is red.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Row_removed_by_the_migration_is_journalled_as_deleted()
    {
        var s = await ArrangeAsync(Target.DropsRow2).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await ResultRunAsync(
            db, s, await ResultVersionAsync(db).ConfigureAwait(true), DateTime.UtcNow.AddHours(-1), s.Doc.TableInstanceId, $"R2_{s.Tag}")
            .ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
        Assert.True(JsonDocument.Parse(body).RootElement.GetProperty("applied").GetBoolean());

        await SupersedeRunsAsync(db, s).ConfigureAwait(true);
        var removed = s.Doc.RowIds[1];
        Assert.True(await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == s.Doc.PeriodKey.Value && r.Id == removed)
            .Select(r => r.IsDeleted).SingleAsync().ConfigureAwait(true));

        Assert.Equal(
            [$"{s.Doc.PeriodKey.Value}/{s.Doc.TableInstanceId}/{removed}/R2_{s.Tag}/2/VersionMigration/0"],
            await RowJournalAsync(db, s.Doc.DocumentId).ConfigureAwait(true));
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Anchor_row_restored_by_the_migration_is_journalled_as_restored()
    {
        var y = await ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        try
        {
            // Row 2 lives in November with a non-month value; its anchor row is removed: the anchor step restores it.
            await PutC2Async(y, 209911, rowIndex: 1, 8m).ConfigureAwait(true);
            long restored;
            await using (var db = y.Builder.CreateContext())
            {
                restored = (await AnchorRowIdsAsync(db, y).ConfigureAwait(true))[1];
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {YearAnchor} AND Id = {restored}").ConfigureAwait(true);
            }

            var (_, _, app) = await DryAndApplyAsync(y).ConfigureAwait(true);
            app.Dispose();

            await using (var db = y.Builder.CreateContext())
            {
                var row = await db.TableRows.AsNoTracking()
                    .SingleAsync(r => r.PeriodKeyValue == YearAnchor && r.Id == restored).ConfigureAwait(true);
                Assert.False(row.IsDeleted);
                Assert.Equal(
                    [$"{YearAnchor}/{row.TableInstanceId}/{restored}/{row.RowKeyValue}/3/VersionMigration/0"],
                    await RowJournalAsync(db, y.Doc.DocumentId).ConfigureAwait(true));
            }
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The row journal of the document: period/instance/row/key/action/origin/user. Entries without a row (the mark of a whole sheet)
    /// are left out: <c>ResultsStaleAsync</c> sees them.
    /// </summary>
    private static Task<List<string>> RowJournalAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, long documentId)
        => db.Database.SqlQuery<string>($"""
            SELECT CONCAT(PeriodKey, N'/', TableInstanceId, N'/', TableRowId, N'/', RowKey, N'/', Action, N'/', Origin, N'/', ChangedByUserId) AS Value
              FROM aud.RowChange
             WHERE DocumentId = {documentId} AND TableRowId <> 0
             ORDER BY Id
            """).ToListAsync();
}
