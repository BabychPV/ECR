using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-shared-value-once: a year sheet has an instance in every month, and the wide view repeats its rows in each of them. A report that
/// adds up a data set must count a value as often as it was entered: once.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide, "N_M09")]
    [InlineData(ReportDatasetSourceShape.MonthRows, "N")]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_sum_over_a_data_set_counts_a_value_of_a_year_sheet_once(ReportDatasetSourceShape shape, string september)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var rows = new Dictionary<int, long>();
            for (var period = 209901; period <= 209912; period++)
            {
                rows[period] = (await InstanceAsync(doc, period, v.TableId)).R1;
            }

            // One shared value (kept in January) and one value of September; nothing else is stored.
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {rows[209901]}, {v.Cols["SHARED"]}, {v.TableId}, 11, 0),
                       (209909, {rows[209909]}, {v.Cols["N_M09"]}, {v.TableId}, 5, 0)
                """);
            await GenerateAsync(v.VersionId, routing: false);
            var view = await PublishDatasetAsync(tpl, shape, september);

            var sums = Assert.Single(await QueryAsync(
                $"SELECT SUM([Shared]), SUM([September]) FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((11m, 5m), ((decimal?)sums[0], (decimal?)sums[1]));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The year row is approved only when every month with a value is; otherwise it has the lowest status of them. A shared value counts for
    /// the month that keeps it (January), a month without a value does not count. Statuses: 0 draft, 1 submitted, 2 approved, 3 rejected.
    /// </summary>
    [Theory]
    [InlineData(2, 2, 0, 2)] // March is a draft, but has no value
    [InlineData(2, 0, 2, 0)]
    [InlineData(2, 1, 2, 1)]
    [InlineData(2, 3, 2, 3)]
    [InlineData(0, 2, 2, 0)]
    [InlineData(1, 3, 2, 3)] // rejected is lower than submitted
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task The_status_of_a_year_row_is_the_lowest_of_its_months_with_values(int january, int september, int march, int expected)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1);
            await StatesAsync(doc, v.TableId, (209901, january), (209909, september), (209903, march));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT _PeriodKey, _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((209901, (byte)expected), ((int)row[0]!, (byte)row[1]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>A document whose January was never opened: a row stands in its first month, no value is lost.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_row_that_starts_later_in_the_year_is_not_lost()
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 1, firstMonth: 4);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT _PeriodKey, [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((209904, 5m), ((int)row[0]!, (decimal)row[1]!));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A copy of the sheet has numbers of its own in every month: none of its rows is left out, and the original stays one row.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_copy_of_the_sheet_keeps_its_rows_of_every_month()
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1);
            long copyId;
            await using (var db = _sql.CreateContext())
            {
                var original = new DocumentSheet(doc, await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).FirstAsync());
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;
            }

            var march = (await InstanceAsync(doc, 209903, v.TableId, copyId)).R1;
            var september = (await InstanceAsync(doc, 209909, v.TableId, copyId)).R1;
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209903, {march}, {v.Cols["N_M09"]}, {v.TableId}, 55, 0), (209909, {september}, {v.Cols["N_M09"]}, {v.TableId}, 99, 0)
                """);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var rows = (await QueryAsync(
                    $"SELECT _SheetCopyOrdinal, _PeriodKey, [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' "
                    + "ORDER BY _SheetCopyOrdinal, _PeriodKey"))
                .Select(r => ((short)r[0]!, (int)r[1]!, (decimal?)r[2]));

            Assert.Equal([(1, 209901, 5m), (2, 209903, 55m), (2, 209909, 99m)], rows);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A monthly template: every month keeps its own row, and the text of the view has nothing about years.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_monthly_template_keeps_a_row_for_each_month()
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 0, firstMonth: 1);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            Assert.Equal(12, (await QueryAsync($"SELECT 1 FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'")).Count);
            Assert.DoesNotContain("fn_DatasetYear", await DefinitionAsync(view), StringComparison.Ordinal);
            await using var db = _sql.CreateContext();
            Assert.False((await new ReportDatasetViewGenerator(db)
                .DescribeSourceAsync(tpl, "S", "T", ReportDatasetSourceShape.Wide, default)).OneRowAYear);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>Instances from the first month to December; 11 shared (kept in the first month, if that is January) and 5 in September.</summary>
    private async Task<(string Template, Version Version, long Document)> YearSheetAsync(int layout, int firstMonth)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddMixedVersionAsync(templateId);
        await SetLayoutAsync(v.VersionId, layout);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        for (var month = firstMonth; month <= 12; month++)
        {
            var row = (await InstanceAsync(doc, 209900 + month, v.TableId)).R1;
            if (month is 1 or 9)
            {
                await ExecuteAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    VALUES ({209900 + month}, {row}, {v.Cols[month == 1 ? "SHARED" : "N_M09"]}, {v.TableId}, {(month == 1 ? 11 : 5)}, 0)
                    """);
            }
        }

        await GenerateAsync(v.VersionId, routing: false);
        return (tpl, v, doc);
    }

    /// <summary>Approval states of the document, instead of those it had.</summary>
    private async Task StatesAsync(long documentId, int tableId, params (int Period, int Status)[] states)
    {
        await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {documentId}");
        await using var db = _sql.CreateContext();
        var sheetId = states.Length == 0 ? 0 : await db.TableDefs.Where(t => t.Id == tableId).Select(t => t.SheetDefId).FirstAsync();
        foreach (var (period, _) in states)
        {
            db.ApprovalStates.Add(new ApprovalState(documentId, sheetId, period));
        }

        await db.SaveChangesAsync();
        foreach (var (period, status) in states)
        {
            await ExecuteAsync($"UPDATE wf.ApprovalState SET [Status] = {status} WHERE DocumentId = {documentId} AND PeriodKey = {period}");
        }
    }

    private async Task<string> PublishDatasetAsync(string template, ReportDatasetSourceShape shape, string september)
    {
        var code = "Once" + Guid.NewGuid().ToString("N")[..10];
        var source = new DatasetSourceSpec(
            null, template, "S", "T", shape, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec>
            {
                ["Shared"] = new(ReportDatasetMapKind.Column, Column: "SHARED"),
                ["September"] = new(ReportDatasetMapKind.Column, Column: september),
            });
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
            [new DatasetColumnSpec("Shared", ReportDatasetColumnKind.Number), new DatasetColumnSpec("September", ReportDatasetColumnKind.Number)],
            [source]);

        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
        var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");

        return result.ViewName;
    }
}
