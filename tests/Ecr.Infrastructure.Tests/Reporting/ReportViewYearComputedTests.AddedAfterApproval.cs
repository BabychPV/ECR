// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.AddedAfterApproval.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F13: a row added after the first month was approved. The page of a year shows it and leaves it out of its sums until the month is returned, in the columns
/// of that month and of no month; in the columns of the other months the row counts (<c>LateRows.AreLeftOutOf</c>). The reports of a year say the same in
/// <c>_AddedAfterApproval</c>, so a sum of a report can be that of the page.
/// </summary>
/// <remarks>
/// Mutations: <c>05-rpt-views.sql | ti.PeriodKey, ti.Id) AS late) THEN 1 | ti.PeriodKey, ti.Id) AS late) THEN 0</c>;
/// <c>05-rpt-views.sql | mo.[_Month] IN (0, w.[_PeriodKey] % 100) | mo.[_Month] &gt;= 0</c>;
/// <c>05-rpt-views.sql | (cd.IsMonthColumn = 0 OR cd.MonthNumber = cv.PeriodKey % 100) | 1 = 1</c>.
/// </remarks>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Requirement", "F13")]
    public async Task A_row_added_after_the_approval_stays_in_the_reports_of_a_year_and_is_marked(bool routing, bool archived)
    {
        long doc = 0;
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddSignVersionAsync(templateId);
            doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var january = await InstanceAsync(doc, 209901, v.TableId);
            await InstanceAsync(doc, 209902, v.TableId);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["A"], 1, calculated: false);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["A"], 2, calculated: false, "R2");
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["N_M01"], 4, calculated: false, "R2");
            await AddCellAsync(doc, v.TableId, 209902, v.Cols["N_M02"], 5, calculated: false, "R2");
            await GenerateAsync(v.VersionId, routing);
            if (archived)
            {
                await MoveToArchiveAsync(doc);
            }

            var wide = new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") };

            // Nothing approved: no row is later than an approval.
            foreach (var view in wide)
            {
                Assert.Equal(["209901 R1 0", "209901 R2 0", "209902 R1 0", "209902 R2 0"], await SignsAsync(view, doc));
            }

            // January is approved with R1; R2 came after it.
            await StatesAsync(doc, v.TableId, (209901, 2));
            await MarkApprovalAsync(doc, january.R1);
            foreach (var view in wide)
            {
                Assert.Equal(["209901 R1 0", "209901 R2 1", "209902 R1 0", "209902 R2 0"], await SignsAsync(view, doc));
                Assert.Equal(["209901 0 R1 0", "209901 0 R2 1", "209901 1 R2 1", "209902 2 R2 0"], await MonthSignsAsync(view + "_m", doc));
            }

            Assert.Equal(["A 209901 R1 1 0", "A 209901 R2 2 1", "N_M01 209901 R2 4 1", "N_M02 209902 R2 5 0"], await LongSignsAsync(doc));

            // January is returned: the row is one of its rows again.
            await StatesAsync(doc, v.TableId, (209901, 0));
            Assert.Equal(["209901 R1 0", "209901 R2 0", "209902 R1 0", "209902 R2 0"], await SignsAsync(wide[0], doc));
            Assert.Equal(["A 209901 R1 1 0", "A 209901 R2 2 0", "N_M01 209901 R2 4 0", "N_M02 209902 R2 5 0"], await LongSignsAsync(doc));
        }
        finally
        {
            await RemoveFromArchiveAsync(doc);
            await StatesAsync(doc, 0);
            await CleanupAsync();
        }
    }

    /// <summary>A year of quarters has no period 5, so May stays in the first sheet: the page counts it there, and leaves only January out.</summary>
    [Fact]
    [Trait("Requirement", "F13")]
    public async Task A_number_of_another_month_in_the_same_sheet_has_no_mark()
    {
        long doc = 0;
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddSignVersionAsync(templateId);
            doc = await NewDocumentAsync(v.VersionId, PeriodKind.Quarterly);
            var first = await InstanceAsync(doc, 209901, v.TableId);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["N_M01"], 4, calculated: false, "R2");
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["N_M05"], 5, calculated: false, "R2");
            await GenerateAsync(v.VersionId, routing: true);
            await StatesAsync(doc, v.TableId, (209901, 2));
            await MarkApprovalAsync(doc, first.R1);

            Assert.Equal(["N_M01 209901 R2 4 1", "N_M05 209901 R2 5 0"], await LongSignsAsync(doc));
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1_m"), Sanitize($"v_{tpl}_S_T_m") })
            {
                Assert.Equal(["209901 1 R2 1", "209901 5 R2 0"], await MonthSignsAsync(view, doc));
            }
        }
        finally
        {
            await StatesAsync(doc, 0);
            await CleanupAsync();
        }
    }

    /// <summary>A copy of a sheet has an approval of its own and no late rows: its page counts every row.</summary>
    [Fact]
    [Trait("Requirement", "F13")]
    public async Task A_row_of_a_copy_of_the_sheet_has_no_mark()
    {
        long doc = 0;
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddSignVersionAsync(templateId);
            doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            long copyId;
            await using (var db = _sql.CreateContext())
            {
                var sheetId = await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).FirstAsync();
                var original = new DocumentSheet(doc, sheetId);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;
                db.ApprovalStates.Add(new ApprovalState(doc, sheetId, 209901, copyId));
                await db.SaveChangesAsync();
            }

            var rows = await InstanceAsync(doc, 209901, v.TableId, copyId);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["A"], 2, calculated: false, "R2");
            await GenerateAsync(v.VersionId, routing: true);
            await ExecuteAsync($"UPDATE wf.ApprovalState SET [Status] = 2 WHERE DocumentId = {doc}");
            await MarkApprovalAsync(doc, rows.R1);

            Assert.Equal(["209901 R1 0", "209901 R2 0"], await SignsAsync(Sanitize($"v_{tpl}_S_T"), doc));
            Assert.Equal(["A 209901 R2 2 0"], await LongSignsAsync(doc));
        }
        finally
        {
            await StatesAsync(doc, 0);
            await CleanupAsync();
        }
    }

    /// <summary>
    /// January was approved without the column ADDED, so the long view shows its numbers under February. The row that came after that approval is still a late
    /// row of January, and the page leaves its number out.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F13")]
    public async Task A_late_row_keeps_its_mark_in_a_column_that_is_shown_under_a_later_month()
    {
        try
        {
            var world = await LateWorldAsync(1, TableLayoutKind.MonthsInColumns, 2);
            await AddCellAsync(world.Doc, world.New.TableId, 209901, world.New.Cols["ADDED"], 50, calculated: false, "R2");
            await LateStatesAsync(world, (209901, Approved));
            await ExecuteAsync($"""
                UPDATE a SET ApprovedRowMark = (SELECT r.Id FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                                                 WHERE i.DocumentId = a.DocumentId AND i.TableDefId = {world.New.TableId} AND i.PeriodKey = 209901 AND r.RowKey = N'R1')
                  FROM wf.ApprovalState AS a WHERE a.DocumentId = {world.Doc} AND a.PeriodKey = 209901
                """);

            Assert.Equal(
                ["ADDED 209902 R1 100 0", "ADDED 209902 R2 50 1"],
                (await LongSignsAsync(world.Doc)).Where(s => s.StartsWith("ADDED ", StringComparison.Ordinal)));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>A template with a table for each month: its reports leave the row out, as its page does, so there is nothing to mark.</summary>
    [Fact]
    [Trait("Requirement", "F13")]
    public async Task A_table_for_each_month_leaves_the_row_out_and_has_no_mark()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 0);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var january = await InstanceAsync(doc, 209901, v.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {january.R1}, {v.Cols["A"]}, {v.TableId}, 1, 0), (209901, {january.R2}, {v.Cols["A"]}, {v.TableId}, 2, 0)
                """);
            await GenerateAsync(v.VersionId, routing: false);
            await StatesAsync(doc, v.TableId, (209901, 2));
            await ExecuteAsync($"UPDATE wf.ApprovalState SET ApprovedRowMark = {january.R1} WHERE DocumentId = {doc} AND PeriodKey = 209901");

            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                Assert.False(await HasColumnAsync(view, "_AddedAfterApproval"), view);
                Assert.Equal("R1", Assert.Single(await QueryAsync($"SELECT _RowKey FROM rpt.[{view}] WHERE _DocumentId = {doc}"))[0]);
            }

            Assert.Equal(["A 209901 R1 1 0"], await LongSignsAsync(doc));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>A year table with A (no month), N_M01, N_M02 and N_M05.</summary>
    private async Task<Version> AddSignVersionAsync(int templateId)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, "1", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        List<ColumnDef> columns = [new(table.Id, EcrCode.Create("A"), Name("A"), 1, CellDataType.Decimal)];
        foreach (var month in new byte[] { 1, 2, 5 })
        {
            var column = new ColumnDef(table.Id, EcrCode.Create($"N_M0{month}"), Name($"N_M0{month}"), 1 + month, CellDataType.Decimal);
            column.SetMonth(true, month);
            columns.Add(column);
        }

        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        await SetLayoutAsync(version.Id, 1);
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal));
    }

    /// <summary>The approval of the first month knows the rows up to this one.</summary>
    private Task MarkApprovalAsync(long documentId, long lastRow)
        => ExecuteAsync($"UPDATE wf.ApprovalState SET ApprovedRowMark = {lastRow} WHERE DocumentId = {documentId} AND PeriodKey = 209901");

    /// <summary>The year of the document lies in the archive, under the same keys, and no longer among the live tables.</summary>
    private Task MoveToArchiveAsync(long documentId)
        => ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT i.PeriodKey, i.Id, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId FROM doc.TableInstance AS i WHERE i.DocumentId = {documentId};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt, IsOrphaned)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.ModifiedAt, r.IsOrphaned
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {documentId};
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.IsCalculated, c.IsEmpty
              FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {documentId};
            DELETE c FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {documentId};
            DELETE r FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {documentId};
            DELETE FROM doc.TableInstance WHERE DocumentId = {documentId};
            """);

    private Task RemoveFromArchiveAsync(long documentId)
        => ExecuteAsync($"""
            DELETE c FROM arc.CellValue AS c JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {documentId};
            DELETE r FROM arc.TableRow AS r JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {documentId};
            DELETE FROM arc.TableInstance WHERE DocumentId = {documentId};
            """);

    private Task<string[]> SignsAsync(string view, long documentId)
        => LinesAsync($"SELECT CONCAT(_PeriodKey, N' ', _RowKey, N' ', _AddedAfterApproval) FROM rpt.[{view}] WHERE _DocumentId = {documentId} ORDER BY _PeriodKey, _RowKey");

    /// <summary>Month, row and mark of the numbers that a view with a row for each month shows.</summary>
    private Task<string[]> MonthSignsAsync(string view, long documentId)
        => LinesAsync($"""
            SELECT CONCAT(_PeriodKey, N' ', _Month, N' ', _RowKey, N' ', _AddedAfterApproval) FROM rpt.[{view}]
             WHERE _DocumentId = {documentId} AND ([A] IS NOT NULL OR [N] IS NOT NULL) ORDER BY _PeriodKey, _Month, _RowKey
            """);

    private Task<string[]> LongSignsAsync(long documentId)
        => LinesAsync($"""
            SELECT CONCAT(ColumnCode, N' ', PeriodKey, N' ', RowKey, N' ', CAST(ValueNumeric AS int), N' ', _AddedAfterApproval)
              FROM rpt.v_DocumentCells WHERE DocumentId = {documentId} ORDER BY ColumnCode, PeriodKey, RowKey
            """);

    private async Task<string[]> LinesAsync(string query) => [.. (await QueryAsync(query)).Select(r => (string)r[0]!)];
}
