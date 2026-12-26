// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.WaitingValues.cs
using System.Net;
using Ecr.Application.Documents.Waiting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-held-back-values: a move to another template version takes the waiting values along with their cells and with the sheets that
/// block them; what the new version does not have goes.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Waiting_values_move_to_the_new_version_with_their_cells_and_blockers()
    {
        var s = await ArrangeAsync(Target.AddsC4Only).ConfigureAwait(true);
        var period = s.Doc.PeriodKey.Value;
        var column = s.Doc.ColumnDefIds[0];
        const int gone = 2_000_000_001;
        var blockers = WaitingBlockers.Json(
        [
            new(s.Doc.SheetDefId, null, [period], Shared: false),
            new(gone, 77, [period], Shared: true),
        ]);
        await using (var arrange = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            foreach (var id in new[] { column, gone })
            {
                await arrange.Database.ExecuteSqlAsync($"""
                    INSERT ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value,
                                                 Reason, BlockersJson, BlockersHash, SourceEntityId, MapId, Since, LastSeenAt)
                    VALUES ({period}, {s.Doc.TableInstanceId}, N'ROW_A', {id}, 1, {s.Doc.DocumentId}, {s.Doc.TableDefId}, N'5', 1,
                            {blockers}, CAST(HASHBYTES('SHA2_256', {blockers}) AS binary(32)), 1, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
                    """).ConfigureAwait(true);
            }
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var moved = Assert.Single(await db.WaitingCellValues.AsNoTracking()
            .Where(w => w.DocumentId == s.Doc.DocumentId).ToListAsync().ConfigureAwait(true));
        Assert.Equal((s.TargetTableDefId, "5"), (moved.TableDefId, moved.Value));
        var codes = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Id == column || c.Id == moved.ColumnDefId)
            .Select(c => new { c.TableDefId, c.Code })
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, codes.Count);
        Assert.Single(codes.Select(c => c.Code.ToString()).Distinct());
        Assert.Contains(codes, c => c.TableDefId == s.TargetTableDefId);

        var blocker = Assert.Single(WaitingBlockers.Parse(moved.BlockersJson));
        Assert.Equal((s.TargetSheetDefId, (long?)null, false), (blocker.SheetDefId, blocker.CopyId, blocker.Shared));
        Assert.Equal([period], blocker.Periods);
        var month = Assert.Single(await db.WaitingBlockerMonths.AsNoTracking()
            .Where(k => k.BlockersHash == moved.BlockersHash).ToListAsync().ConfigureAwait(true));
        Assert.Equal((s.TargetSheetDefId, 0L, period), (month.SheetDefId, month.CopyKey, month.PeriodKey));
    }
}
