using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>B14: a copy of a sheet that is being worked on, beside originals that are approved. The move changes no number of the copy, and none appears.</summary>
/// <remarks>The check of the approved months looks at originals only: a copy keeps and shows the values of each month itself (<c>LockedMonthChanges</c>).</remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The project moves from March on. Every month of the copy has a number of its own, and every original is approved.</summary>
    /// <param name="layout">Layout of both versions.</param>
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies)]
    [InlineData(TemplateLayout.YearWithMonthColumns)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B14")]
    public async Task An_open_copy_beside_approved_originals_keeps_its_numbers_over_a_move_from_a_month(TemplateLayout layout)
    {
        long copyId = 0;
        List<string> stored = [];
        List<string> shown = [];
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            ApprovedPeriods = [209901, 209902, 209903, 209904],
            BeforeMigrateAsync = async x =>
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                int[] versions = [x.SourceVersionId, x.TargetVersionId];
                await db.TemplateVersions.Where(v => versions.Contains(v.Id))
                    .ExecuteUpdateAsync(v => v.SetProperty(t => t.Layout, layout)).ConfigureAwait(false);
                var original = await db.DocumentSheets
                    .SingleAsync(s => s.DocumentId == x.DocumentId && s.CopyOfId == null && s.SheetDefId == x.S.Doc.SheetDefId).ConfigureAwait(false);
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync().ConfigureAwait(false);
                copyId = copy.Id;
                foreach (var (period, instance) in x.Instances)
                {
                    var own = period % 100 * 1000m;
                    await db.Database.ExecuteSqlAsync($"""
                        DECLARE @i bigint, @r bigint;
                        SET @i = NEXT VALUE FOR doc.TableInstanceSeq;
                        SET @r = NEXT VALUE FOR doc.TableRowSeq;
                        INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, CreatedAt, ModifiedAt)
                        SELECT PeriodKey, @i, DocumentId, TableDefId, {copyId}, CreatedAt, ModifiedAt FROM doc.TableInstance WHERE PeriodKey = {period} AND Id = {instance.TableInstanceId};
                        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                        SELECT PeriodKey, @r, @i, RowKey, RowDefId, Ordinal, ModifiedAt FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {instance.RowIds[0]};
                        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueRegistryEntryId, IsEmpty)
                        SELECT PeriodKey, @r, ColumnDefId, TableDefId, ValueString, ValueNumeric + {own}, ValueRegistryEntryId, IsEmpty
                          FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = {instance.RowIds[0]};
                        """).ConfigureAwait(false);
                }

                stored = await StoredOfCopyAsync(x.DocumentId, copyId).ConfigureAwait(false);
                shown = await ShownAsync(x).ConfigureAwait(false);

                // Two values in each of the four months.
                Assert.Equal(8, stored.Count);
                Assert.NotEmpty(shown);
            },
        }).ConfigureAwait(true);

        Assert.Equal(stored, await StoredOfCopyAsync(w.DocumentId, copyId).ConfigureAwait(true));
        Assert.Equal(shown, await ShownAsync(w).ConfigureAwait(true));

        // What the page of each month of the copy shows, asked of a server that remembers nothing.
        async Task<List<string>> ShownAsync(FromMonthWorld x)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var instances = await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == x.DocumentId && i.SheetCopyId == copyId)
                .OrderBy(i => i.PeriodKeyValue).Select(i => new { i.Id, i.PeriodKeyValue }).ToListAsync().ConfigureAwait(false);
            using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = "true" } };
            using var reader = await SignedInAsync(app, x.S.UserName).ConfigureAwait(false);
            var numbers = new List<string>();
            foreach (var instance in instances)
            {
                using var page = await reader.GetAsync(new Uri($"/api/v1/documents/{x.DocumentId}/tables/{instance.Id}", UriKind.Relative)).ConfigureAwait(false);
                var text = await page.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(page.IsSuccessStatusCode, $"{page.StatusCode}: {text} {app.ErrorsText}");
                numbers.AddRange(
                    from row in JsonSerializer.Deserialize<JsonElement>(text).GetProperty("rows").EnumerateArray()
                    from cell in row.GetProperty("cells").EnumerateObject()
                    where cell.Value.ValueKind != JsonValueKind.Null
                    orderby cell.Name
                    select $"{instance.PeriodKeyValue}|{cell.Name}|{cell.Value}");
            }

            return numbers;
        }
    }

    /// <summary>
    /// A move to a year template. In the copy a person has typed a number in October alone, and the move puts it into the first month too, in a copy as in an
    /// original. The first month of the original is approved: the move is refused and names it, and the copy has the numbers it had.
    /// </summary>
    /// <remarks>On purpose stricter than needed: what the move writes into the first month is known by the sheet, not by the copy.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B14")]
    public Task An_open_copy_beside_an_approved_first_month_keeps_its_numbers_because_the_move_is_refused()
        => SharedMoveAsync(
            [new(October, SharedRow, 55m)], [],
            async (client, y, sheets) =>
            {
                long copyId;
                await using (var db = y.Builder.CreateContext())
                {
                    copyId = await db.DocumentSheets
                        .Where(s => s.DocumentId == y.Doc.DocumentId && s.SheetDefId == sheets.Source.Sheet && s.CopyOfId != null).Select(s => s.Id)
                        .SingleAsync().ConfigureAwait(false);
                    foreach (var period in new[] { YearAnchor, October })
                    {
                        await PutSharedAsync(db, y.Doc.DocumentId, sheets.Source, period, [new(period, SharedRow, 7m)]).ConfigureAwait(false);
                        db.ApprovalStates.Add(StateOf(y, sheets.Source.Sheet, period, approved: true));
                    }

                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                var before = await StoredOfCopyAsync(y.Doc.DocumentId, copyId).ConfigureAwait(false);
                Assert.Single(before);
                await AssertRefusedAsync(
                    client, y, $"{SharedSheetCode}|{YearAnchor}|Approved", "sheetsLocked", "err.ECR-DOC-0409.migrateSheetsLocked").ConfigureAwait(false);
                Assert.Equal(before, await StoredOfCopyAsync(y.Doc.DocumentId, copyId).ConfigureAwait(false));
            },
            approveCopy: true, valuesOnCopy: true);

    /// <summary>Every number and text of a copy, with its month, row and column by their codes.</summary>
    private async Task<List<string>> StoredOfCopyAsync(long documentId, long copyId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var values = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(i.PeriodKey, N'|', r.RowKey, N'|', c.Code, N'|', v.ValueString, N'|', FORMAT(v.ValueNumeric, N'0.####', N'en-US')) AS [Value]
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
              JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.IsEmpty = 0
              JOIN cfg.ColumnDef AS c ON c.Id = v.ColumnDefId
             WHERE i.DocumentId = {documentId} AND i.SheetCopyId = {copyId}
            """).ToListAsync().ConfigureAwait(false);
        return [.. values.Order(StringComparer.Ordinal)];
    }
}
