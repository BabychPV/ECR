// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.AddedAfterApproval.cs
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F13: a row added after a month was approved counts nowhere until the month is returned. The page of a year keeps showing it, and so do the reports of a
/// year: they say in <c>_AddedAfterApproval</c> that the row is no part of what was approved, so a sum of a report can leave it out as the page does.
/// </summary>
/// <remarks>Mutation: <c>05-rpt-views.sql | THEN 1 ELSE 0 END AS bit) AS [_AddedAfterApproval] | THEN 0 ELSE 0 END AS bit) AS [_AddedAfterApproval]</c> turns it red.</remarks>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "F13")]
    public async Task A_row_added_after_the_approval_stays_in_the_reports_of_a_year_and_is_marked(bool routing)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var january = await InstanceAsync(doc, 209901, v.TableId);
            await InstanceAsync(doc, 209902, v.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {january.R1}, {v.Cols["A"]}, {v.TableId}, 1, 0), (209901, {january.R2}, {v.Cols["A"]}, {v.TableId}, 2, 0)
                """);
            await GenerateAsync(v.VersionId, routing);
            var wide = new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") };

            // Nothing approved: no row is later than an approval.
            foreach (var view in wide)
            {
                Assert.Equal(["209901 R1 0", "209901 R2 0", "209902 R1 0", "209902 R2 0"], await SignsAsync(view, doc));
            }

            // January is approved with R1; R2 came after it.
            await StatesAsync(doc, v.TableId, (209901, 2));
            await ExecuteAsync($"UPDATE wf.ApprovalState SET ApprovedRowMark = {january.R1} WHERE DocumentId = {doc} AND PeriodKey = 209901");
            foreach (var view in wide)
            {
                Assert.Equal(["209901 R1 0", "209901 R2 1", "209902 R1 0", "209902 R2 0"], await SignsAsync(view, doc));
                Assert.Equal(["209901 R1 0", "209901 R2 1"], await SignsAsync(view + "_m", doc, " AND [A] IS NOT NULL"));
            }

            Assert.Equal(["R1 1 0", "R2 2 1"], await LongSignsAsync(doc));

            // January is returned: the row is one of its rows again.
            await StatesAsync(doc, v.TableId, (209901, 0));
            Assert.Equal(["209901 R1 0", "209901 R2 0", "209902 R1 0", "209902 R2 0"], await SignsAsync(wide[0], doc));
            Assert.Equal(["R1 1 0", "R2 2 0"], await LongSignsAsync(doc));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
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

            Assert.Equal(["R1 1 0"], await LongSignsAsync(doc));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    private async Task<string[]> SignsAsync(string view, long documentId, string condition = "")
        => [.. (await QueryAsync(
                $"SELECT CONCAT(_PeriodKey, N' ', _RowKey, N' ', _AddedAfterApproval) FROM rpt.[{view}] WHERE _DocumentId = {documentId}{condition} ORDER BY _PeriodKey, _RowKey"))
            .Select(r => (string)r[0]!)];

    private async Task<string[]> LongSignsAsync(long documentId)
        => [.. (await QueryAsync(
                $"SELECT CONCAT(RowKey, N' ', CAST(ValueNumeric AS int), N' ', _AddedAfterApproval) FROM rpt.v_DocumentCells WHERE DocumentId = {documentId} ORDER BY RowKey"))
            .Select(r => (string)r[0]!)];
}
