using System.Globalization;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Reporting;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-month-rows-by-field: a year table with its months in ROWS shows its rows in every month of the views. A data set over it counts a value
/// as often as it was entered: once, like one with months in columns. The month is the one of the row, or of the row it stands under.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// 3 typed in the row of January (R1), 6 calculated in R2, all twelve months open. R2 is a row of March, a row under one of March, or a
    /// total without a month. The address for Excel and SSRS (the view) and the preview give the same numbers.
    /// </summary>
    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide, "march", 0)]
    [InlineData(ReportDatasetSourceShape.Wide, "under march", 0)]
    [InlineData(ReportDatasetSourceShape.Wide, "total", 0)]
    [InlineData(ReportDatasetSourceShape.MonthRows, "march", 3)]
    [InlineData(ReportDatasetSourceShape.MonthRows, "under march", 3)]
    [InlineData(ReportDatasetSourceShape.MonthRows, "total", 0)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_data_set_counts_a_value_of_months_in_rows_once(ReportDatasetSourceShape shape, string second, int month)
    {
        try
        {
            var (tpl, v, doc) = await RowMonthSheetAsync(second, layout: 1, lastMonth: 12);
            var view = await PublishDatasetAsync(tpl, shape, "CALC", shared: "TYPED");

            var sums = Assert.Single(await QueryAsync(
                $"SELECT SUM([Shared]), SUM([September]), COUNT(*) FROM rpt.[{view}] WHERE _DocumentId = {doc}"));
            Assert.Equal((3m, 6m, 2), ((decimal?)sums[0], (decimal?)sums[1], (int)sums[2]!));

            await using var db = _sql.CreateContext();
            var ids = Assert.Single(await QueryAsync(
                $"SELECT (SELECT MAX(Id) FROM cfg.ReportDatasetRevision), (SELECT ProjectId FROM doc.Document WHERE Id = {doc})"));
            var preview = await new ReportDatasetViewGenerator(db).PreviewAsync((int)ids[0]!, (int)ids[1]!, null, null, null, 100, default);
            var names = preview.Columns.ToList();
            decimal Sum(string column) => preview.Rows.Sum(r => (decimal?)r[names.IndexOf(column)] ?? 0m);
            Assert.Equal((3m, 6m), (Sum("Shared"), Sum("September")));

            if (shape == ReportDatasetSourceShape.MonthRows)
            {
                var row = Assert.Single(await QueryAsync(
                    $"SELECT _Month, _PeriodKey FROM rpt.[{Sanitize($"v_{tpl}_S_T")}_mm] WHERE _DocumentId = {doc} AND _RowKey = N'R2'"));
                Assert.Equal((month, month == 0 ? 209901 : 209900 + month), (Convert.ToInt32(row[0], CultureInfo.InvariantCulture), (int)row[1]!));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>Only January is open: the value of the row of March has no other place than January, and it is not lost.</summary>
    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide)]
    [InlineData(ReportDatasetSourceShape.MonthRows)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_row_of_a_month_that_is_not_open_is_kept(ReportDatasetSourceShape shape)
    {
        try
        {
            var (tpl, _, doc) = await RowMonthSheetAsync("march", layout: 1, lastMonth: 1);
            var view = await PublishDatasetAsync(tpl, shape, "CALC", shared: "TYPED");

            var row = Assert.Single(await QueryAsync(
                $"SELECT [September], _PeriodKey FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R2'"));

            Assert.Equal((6m, 209901), ((decimal?)row[0], (int)row[1]!));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// A row has the status of its month; a calculated total without a month - the lowest of the months with values (January is approved).
    /// </summary>
    [Theory]
    [InlineData("march", 0, 0)]
    [InlineData("march", 2, 2)]
    [InlineData("under march", 1, 1)]
    [InlineData("total", 0, 2)] // no row of March, so its draft does not matter
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_row_of_a_month_has_the_status_of_that_month(string second, int march, int expected)
    {
        try
        {
            var (tpl, v, doc) = await RowMonthSheetAsync(second, layout: 1, lastMonth: 12);
            await StatesAsync(doc, v.TableId, (209901, 2), (209903, march));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "CALC", shared: "TYPED");

            var shown = (await QueryAsync($"SELECT _RowKey, _Status FROM rpt.[{view}] WHERE _DocumentId = {doc}"))
                .ToDictionary(r => (string)r[0]!, r => (byte)r[1]!);

            Assert.Equal(((byte)2, (byte)expected), (shown["R1"], shown["R2"]));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>The total stands above a draft of January: it is not approved, although nothing else is open.</summary>
    [Fact]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_total_of_months_in_rows_is_not_approved_before_its_months()
    {
        try
        {
            var (tpl, v, doc) = await RowMonthSheetAsync("total", layout: 1, lastMonth: 12, firstRowMonth: 3);
            await StatesAsync(doc, v.TableId, (209901, 2), (209903, 0));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "CALC", shared: "TYPED");

            var status = Assert.Single(await QueryAsync($"SELECT _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R2'"));

            Assert.Equal((byte)0, (byte)status[0]!);
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>The row of March has only an old copy in March, nothing where the table is kept: the draft of March does not lower the total.</summary>
    [Fact]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task An_old_copy_of_a_later_month_does_not_count_for_the_status()
    {
        try
        {
            var (tpl, v, doc) = await RowMonthSheetAsync("total", layout: 1, lastMonth: 12, firstRowMonth: 3, typed: false);
            await StatesAsync(doc, v.TableId, (209901, 2), (209903, 0));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "CALC", shared: "TYPED");

            var row = Assert.Single(await QueryAsync($"SELECT [September], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R2'"));

            Assert.Equal((6m, (byte)2), ((decimal?)row[0], (byte)row[1]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>A monthly template: every month has rows and numbers of its own, whatever months the rows name.</summary>
    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide)]
    [InlineData(ReportDatasetSourceShape.MonthRows)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_monthly_template_with_months_in_rows_keeps_a_row_for_each_month(ReportDatasetSourceShape shape)
    {
        try
        {
            var (tpl, _, doc) = await RowMonthSheetAsync("march", layout: 0, lastMonth: 3);
            var view = await PublishDatasetAsync(tpl, shape, "CALC", shared: "TYPED");

            Assert.Equal(6, (await QueryAsync($"SELECT 1 FROM rpt.[{view}] WHERE _DocumentId = {doc}")).Count);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private async Task<(string Template, Version Version, long Document)> RowMonthSheetAsync(
        string second, int layout, int lastMonth, byte firstRowMonth = 1, bool typed = true)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddRowMonthVersionAsync(templateId, rowMonths: true, firstRowMonth, second);
        await SetLayoutAsync(v.VersionId, layout);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        for (var month = 1; month <= lastMonth; month++)
        {
            await InstanceAsync(doc, 209900 + month, v.TableId);
        }

        if (typed)
        {
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["TYPED"], 3, calculated: false);
        }

        if (layout == 1 && lastMonth >= 3)
        {
            // Copies of March from before the months of the rows were known: they stay stored, and nothing may read them.
            await AddCellAsync(doc, v.TableId, 209903, v.Cols["CALC"], 60, calculated: true);
            await AddCellAsync(doc, v.TableId, 209903, v.Cols["CALC"], 600, calculated: true, "R2");
        }

        await AddCellAsync(doc, v.TableId, 209901, v.Cols["CALC"], 6, calculated: true, "R2");
        await GenerateAsync(v.VersionId, routing: false);
        return (tpl, v, doc);
    }
}
