// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.ApprovedMonth.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-month-rows-by-field: "rows by month" of a monthly version. Its sheets have the columns of all months, so a value of September may stand
/// on the sheet of March. September has only its own sheet: it moves neither with an edit of March nor with an approval.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_month_takes_only_its_own_sheet(bool yearVersionLater)
    {
        try
        {
            var (views, doc, version) = await MonthlySheetAsync(yearVersionLater);
            await AddCellAsync(doc, version.TableId, 209909, version.Cols["C_M09"], 5, calculated: false);
            await AddCellAsync(doc, version.TableId, 209903, version.Cols["C_M09"], 100, calculated: false);

            // Nothing approved: the approver sees the number that is kept.
            Assert.All(await SeptemberAsync(views, doc), sum => Assert.Equal(5m, sum));

            await StatesAsync(doc, version.TableId, (209909, 2), (209903, 0));
            Assert.All(await SeptemberAsync(views, doc), sum => Assert.Equal(5m, sum));

            await ExecuteAsync($"UPDATE doc.CellValue SET ValueNumeric = 200 WHERE PeriodKey = 209903 AND TableDefId = {version.TableId} AND ColumnDefId = {version.Cols["C_M09"]}");
            Assert.All(await SeptemberAsync(views, doc), sum => Assert.Equal(5m, sum));

            // Neither the submission nor the approval of March moves the approved September.
            await StatesAsync(doc, version.TableId, (209909, 2), (209903, 1));
            Assert.All(await SeptemberAsync(views, doc), sum => Assert.Equal(5m, sum));

            await StatesAsync(doc, version.TableId, (209909, 2), (209903, 2));
            Assert.All(await SeptemberAsync(views, doc), sum => Assert.Equal(5m, sum));

            // The wide view still has the value, in the row of March.
            Assert.All(
                await Task.WhenAll(views.Select(v => QueryAsync($"SELECT [C_M09] FROM rpt.[{v[..^2]}] WHERE _DocumentId = {doc} AND _PeriodKey = 209903 AND _RowKey = N'R1'"))),
                rows => Assert.Equal(200m, Assert.Single(rows)[0]));

            // An open September does not take the value of an approved March either.
            await StatesAsync(doc, version.TableId, (209903, 2));
            Assert.All(await SeptemberAsync(views, doc), sum => Assert.Equal(5m, sum));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>A column without a month has a value of its own on every sheet of a monthly version: 7 in January, 8 in March, a row for each.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_monthly_version_gives_the_columns_without_a_month_of_every_period(bool yearVersionLater)
    {
        try
        {
            var (views, doc, version) = await MonthlySheetAsync(yearVersionLater);
            await AddCellAsync(doc, version.TableId, 209901, version.Cols["A"], 7, calculated: false);
            await AddCellAsync(doc, version.TableId, 209903, version.Cols["A"], 8, calculated: false);

            foreach (var view in views)
            {
                var rows = await QueryAsync($"SELECT _PeriodKey, [A] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _Month = 0 AND [A] IS NOT NULL ORDER BY _PeriodKey");
                Assert.Equal([(209901, 7m), (209903, 8m)], rows.Select(r => ((int)r[0]!, (decimal)r[1]!)));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// A binding with a condition on a column of another month, which may be open while September is approved. The document shows the number.
    /// The views and "rows by month" show none, whatever that month says: they look for the condition on the sheet of September only, and the
    /// result is not stored in the cell (with a stored one they show that).
    /// </summary>
    /// <remarks>
    /// This is what is shown today, not what is right: the card rpt-month-rows-by-field turns it back to "every report shows 90, as the
    /// document". A condition on a column without a month can't change: one approved month locks it (DependentMonthsApiTests).
    /// </remarks>
    [Fact]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_condition_on_another_month_leaves_the_number_out_of_the_reports_of_an_approved_month()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var rows = await SeedYearAsync(doc, v);
            await SeedCalcAsync(doc, v, rows);
            var (c3, k9) = (v.Cols["C_M03"], v.Cols["K_M09"]);
            var three = MatchText(await SliceAsync(doc, v, rows[209903].Instance, 209903), rows[209903].R1, c3);
            await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{\"{c3}\":\"{three}\"}}' WHERE TableDefId = {v.TableId}");
            await StatesAsync(doc, v.TableId, (209909, 2));
            await GenerateAsync(v.VersionId, routing: false);

            var before = await ShownAsync();
            await ExecuteAsync($"UPDATE doc.CellValue SET ValueNumeric = 4 WHERE PeriodKey = 209903 AND TableDefId = {v.TableId} AND ColumnDefId = {c3}");
            var after = await ShownAsync();

            const string reports = "_v1 -, stable -, _v1_m -, stable_m -";
            Assert.Equal($"grid 90, {reports}", before);
            Assert.EndsWith(reports, after, StringComparison.Ordinal);

            async Task<string> ShownAsync()
            {
                var cell = (await SliceAsync(doc, v, rows[209909].Instance, 209909))
                    .SingleOrDefault(c => c.Address.TableRowId == rows[209909].R1 && c.Address.ColumnDefId == k9)?.Value.ValueNumeric;
                async Task<decimal?> InViewAsync(string view)
                    => (await RowsAsync(view, doc)).Single(r => r.Period == 209909 && r.RowKey == "R1").KM09;
                async Task<decimal?> ByMonthAsync(string view)
                    => (decimal?)Assert.Single(await QueryAsync(
                        $"SELECT [K] FROM rpt.[{view}_m] WHERE _DocumentId = {doc} AND _PeriodKey = 209909 AND _RowKey = N'R1' AND _Month = 9"))[0];
                var (version, stable) = (Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T"));
                return $"grid {Shown(cell)}, _v1 {Shown(await InViewAsync(version))}, stable {Shown(await InViewAsync(stable))}, "
                    + $"_v1_m {Shown(await ByMonthAsync(version))}, stable_m {Shown(await ByMonthAsync(stable))}";
            }
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>
    /// A wide view near the limit of 1,000 columns. The name published first stays while there is room for one name, and where there is room for
    /// none the view with it stays too: data sets read it.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task The_first_published_name_stays_when_the_view_is_full()
    {
        var view = "v_FULL" + Guid.NewGuid().ToString("N")[..10];
        object[] codes =
        [
            new { c = "First", m = 1, y = 0, f = new[] { new { n = "Old", m = 1, o = 1 } } },
            new { c = "Second", m = 1, y = 0, f = new[] { new { n = "Later", m = 1, o = 2 } } },
        ];
        try
        {
            foreach (var (columns, expected) in new[] { (900, "Created Old,Later"), (998, "Altered Old"), (1000, "Skipped Old") })
            {
                var plain = string.Join(", ", Enumerable.Range(1, columns - 3).Select(i => $"1 AS [P{i}]"));
                await ExecuteAsync($"CREATE OR ALTER VIEW rpt.[{view}] AS SELECT 209901 AS [_PeriodKey], 1 AS [First], 2 AS [Second], {plain};");
                var action = (await QueryAsync($"""
                    DECLARE @a nvarchar(16);
                    EXEC rpt.usp_GenerateMonthView @View = N'{view}', @Header = N'test', @Marker = N'-- test', @Codes = N'{JsonSerializer.Serialize(codes)}',
                         @DdlWrap = N'EXEC sys.sp_executesql @d;', @Apply = 1, @Action = @a OUTPUT, @Full = 1;
                    SELECT @a;
                    """))[0][0];
                var names = await QueryAsync(
                    $"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}_mm]') AND name IN (N'Old', N'Later') ORDER BY column_id");

                Assert.Equal(expected, string.Create(CultureInfo.InvariantCulture, $"{action} {string.Join(",", names.Select(n => n[0]))}"));
            }
        }
        finally
        {
            await ExecuteAsync($"DROP VIEW IF EXISTS rpt.[{view}_mm]; DROP VIEW IF EXISTS rpt.[{view}];");
        }
    }

    /// <summary>A document of a monthly version with January, March and September; with a year version published later, or alone.</summary>
    private async Task<(string[] Views, long Document, Version Version)> MonthlySheetAsync(bool yearVersionLater)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var monthly = await AddVersionAsync(templateId, number: "1");
        var doc = await NewDocumentAsync(monthly.VersionId, PeriodKind.Monthly);
        foreach (var period in new[] { 209901, 209903, 209909 })
        {
            await InstanceAsync(doc, period, monthly.TableId);
        }

        await GenerateAsync(monthly.VersionId, routing: false);
        if (yearVersionLater)
        {
            var year = await AddVersionAsync(templateId, number: "2");
            await SetLayoutAsync(year.VersionId, 1);
            await GenerateAsync(year.VersionId, routing: false);
        }

        return ([Sanitize($"v_{tpl}_S_T") + "_m", Sanitize($"v_{tpl}_S_T_v1") + "_m"], doc, monthly);
    }

    private async Task<List<decimal?>> SeptemberAsync(string[] views, long document)
    {
        var sums = new List<decimal?>();
        foreach (var view in views)
        {
            sums.Add((decimal?)(await QueryAsync($"SELECT SUM([C]) FROM rpt.[{view}] WHERE _DocumentId = {document} AND _Month = 9"))[0][0]);
        }

        return sums;
    }
}
