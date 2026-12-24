// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.OlderLayout.cs
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-wide-view-wrong-month: the stable view joins every version of a table. A table that became a year sheet keeps its older monthly
/// versions, and they must not decide which month the numbers of the year sheet come from.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// A month column shows the number of its own month in every row of a year sheet, whatever layout the older versions of the table had:
    /// the formula of September is 9 and its calculation 90, never March's old copy (333) or March's result (30). A document that is
    /// still on the older version keeps the numbers of its own month (444).
    /// </summary>
    [Theory]
    [InlineData(TableLayoutKind.MonthsInColumns)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    public async Task An_older_version_with_another_layout_does_not_change_the_month_of_a_number(TableLayoutKind older)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var old = await AddVersionAsync(templateId, number: "1", layoutKind: older);
            var year = await AddVersionAsync(templateId, number: "2");
            await SetLayoutAsync(year.VersionId, 1);
            var oldDocument = await NewDocumentAsync(old.VersionId, PeriodKind.Monthly);
            var march = await InstanceAsync(oldDocument, 209903, old.TableId);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated)
                VALUES {Cell(209903, march.R1, old.Cols["C_M09"], old.TableId, 444m, null)}
                """);
            var document = await NewDocumentAsync(year.VersionId, PeriodKind.Monthly);
            var rows = await SeedYearAsync(document, year);
            await SeedCalcAsync(document, year, rows);

            await GenerateAsync(old.VersionId, routing: false);
            await GenerateAsync(year.VersionId, routing: false);

            var expected = new List<string>();
            foreach (var period in new[] { 209901, 209903, 209909 })
            {
                expected.Add($"{period} R1: 3 / 9 / 1 / 90");
                expected.Add($"{period} R2: - / - / - / 77");
            }

            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v2"), Sanitize($"v_{tpl}_S_T") })
            {
                var shown = (await RowsAsync(view, document))
                    .Select(r => $"{r.Period} {r.RowKey}: {Shown(r.CM03)} / {Shown(r.CM09)} / {Shown(r.CY)} / {Shown(r.KM09)}").ToList();
                Assert.True(expected.SequenceEqual(shown), $"{view}\nexpected {string.Join("; ", expected)}\nshown    {string.Join("; ", shown)}");
            }

            var before = (await RowsAsync(Sanitize($"v_{tpl}_S_T"), oldDocument)).Single(r => r.RowKey == "R1");
            Assert.Equal((209903, 444m, null), (before.Period, before.CM09, before.CM03));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The other way round: the document stands on a year version, and the newest version of the table has another layout. "Rows by month"
    /// gives each month of the old document once: 3 of March and 9 of September, 90 and 77 calculated; not once for every opened month.
    /// A document of the newer version, where every month has a sheet of its own, takes nothing for September from January and March.
    /// </summary>
    [Theory]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    [InlineData(TableLayoutKind.MonthsInColumns)]
    public async Task A_newer_version_with_another_layout_does_not_multiply_the_months_of_a_year_sheet(TableLayoutKind newer)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var year = await AddVersionAsync(templateId, number: "1");
            await SetLayoutAsync(year.VersionId, 1);
            var monthly = await AddVersionAsync(templateId, number: "2", layoutKind: newer);
            var document = await NewDocumentAsync(year.VersionId, PeriodKind.Monthly);
            await SeedCalcAsync(document, year, await SeedYearAsync(document, year));
            var monthlyDocument = await NewDocumentAsync(monthly.VersionId, PeriodKind.Monthly);
            foreach (var (period, value) in new[] { (209901, 100), (209903, 444) })
            {
                await InstanceAsync(monthlyDocument, period, monthly.TableId);
                await AddCellAsync(monthlyDocument, monthly.TableId, period, monthly.Cols["C_M09"], value, calculated: false);
            }

            await GenerateAsync(year.VersionId, routing: false);
            await GenerateAsync(monthly.VersionId, routing: false);

            var view = Sanitize($"v_{tpl}_S_T") + "_m";
            async Task<string> SumsAsync(long id) => string.Join("; ", (await QueryAsync(
                    $"SELECT _RowKey, SUM([C]), SUM([K]) FROM rpt.[{view}] WHERE _DocumentId = {id} GROUP BY _RowKey ORDER BY _RowKey"))
                .Select(r => $"{r[0]} {Shown((decimal?)r[1])} / {Shown((decimal?)r[2])}"));

            Assert.Equal("R1 12 / 90; R2 - / 77", await SumsAsync(document));
            Assert.Equal("R1 - / -; R2 - / -", await SumsAsync(monthlyDocument));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private static string Shown(decimal? value) => value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "-";
}
