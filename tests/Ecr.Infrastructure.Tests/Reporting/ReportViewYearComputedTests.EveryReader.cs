// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.EveryReader.cs
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F129 (area-f-owner-month-once): numbers that are stored in a year table and stand on no page - an old copy in another month, and a row that the
/// month which keeps the value does not have. One document holds all of them, and the page and every kind of report are asked about it.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <remarks>
    /// Mutations: without the condition on <c>rpt.fn_OtherMonthOwns</c> the long view, or the view by permit, has February's numbers too; a table view
    /// that falls back on the opened month where the owner is empty has R2. Before F71 the typed cases were red for both long views.
    /// </remarks>
    /// <param name="layoutKind">Layout of the table.</param>
    /// <param name="calculated">Whether February's numbers of SHARED were calculated; otherwise typed.</param>
    /// <param name="deletedInJanuary">January's R2 was deleted and keeps its number; otherwise January never had that row.</param>
    [Theory]
    [Trait("Requirement", "area-f-owner-month-once")]
    [InlineData(TableLayoutKind.MonthsInColumns, false, true)]
    [InlineData(TableLayoutKind.MonthsInColumns, true, false)]
    [InlineData(TableLayoutKind.PerPeriodInstance, false, false)]
    [InlineData(TableLayoutKind.PerPeriodInstance, true, true)]
    public async Task A_stored_number_that_no_page_shows_is_in_no_report(TableLayoutKind layoutKind, bool calculated, bool deletedInJanuary)
    {
        const int january = 209901;
        const int february = 209902;
        const int september = 209909;
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId, layoutKind: layoutKind);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var instances = new Dictionary<int, long>();
            foreach (var period in new[] { january, february, september })
            {
                instances[period] = (await InstanceAsync(doc, period, v.TableId)).Instance;
            }

            await AddHeaderPermitAsync(v.VersionId, doc); // without a permit the view by permit has no row at all

            // The two numbers of the page: one of the whole year, kept in January, and one of September.
            await AddCellAsync(doc, v.TableId, january, v.Cols["SHARED"], 11, calculated: false);
            await AddCellAsync(doc, v.TableId, september, v.Cols["PLAIN_M09"], 5, calculated: false);

            // February's copies of both, and its row R2, which January does not have. No formula writes PLAIN_M09, so its copy is a typed one.
            await AddCellAsync(doc, v.TableId, february, v.Cols["SHARED"], 100, calculated);
            await AddCellAsync(doc, v.TableId, february, v.Cols["PLAIN_M09"], 1000, calculated: false);
            await AddCellAsync(doc, v.TableId, february, v.Cols["SHARED"], 10000, calculated, rowKey: "R2");
            if (deletedInJanuary)
            {
                await AddCellAsync(doc, v.TableId, january, v.Cols["SHARED"], 100000, calculated: false, rowKey: "R2");
            }

            var row = $"PeriodKey = {january} AND TableInstanceId = {instances[january]} AND RowKey = N'R2'";
            await ExecuteAsync(deletedInJanuary ? $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE {row}" : $"DELETE FROM doc.TableRow WHERE {row}");
            await GenerateAsync(v.VersionId, routing: false);

            const string shown = "R1 11 5";
            var wrong = new List<string>();
            void Expect(string where, string expected, string answer)
            {
                if (answer != expected)
                {
                    wrong.Add($"{where}: '{answer}' instead of '{expected}'");
                }
            }

            foreach (var (period, instance) in instances)
            {
                var rows = (await QueryAsync($"SELECT Id, RowKey FROM doc.TableRow WHERE PeriodKey = {period} AND TableInstanceId = {instance} AND IsDeleted = 0"))
                    .ToDictionary(r => (long)r[0]!, r => (string)r[1]!);
                var cells = (await ScreenAsync(v.VersionId, instance, period)).Where(c => c.Value.ValueNumeric is not null && rows.ContainsKey(c.Address.TableRowId))
                    .ToDictionary(c => (Row: rows[c.Address.TableRowId], Column: c.Address.ColumnDefId), c => c.Value.ValueNumeric);
                var page = cells.Keys.Select(c => c.Row).Distinct().Order(StringComparer.Ordinal)
                    .Select(r => new object?[] { r, cells.GetValueOrDefault((r, v.Cols["SHARED"])), cells.GetValueOrDefault((r, v.Cols["PLAIN_M09"])) });
                Expect($"page of {period}", shown, Texts([.. page]));
            }

            foreach (var view in new[] { "v_DocumentCells", "v_DocumentCellsByPermit" })
            {
                Expect(view, $"{january} R1 SHARED 11; {september} R1 PLAIN_M09 5", Texts(await QueryAsync(
                    $"SELECT PeriodKey, RowKey, ColumnCode, ValueNumeric FROM rpt.{view} WHERE DocumentId = {doc} AND ValueNumeric IS NOT NULL ORDER BY 1, 2, 3, 4")));
            }

            // A table view repeats the row in the months of the year, each time with the numbers of the page.
            var stable = Sanitize($"v_{tpl}_S_T");
            foreach (var view in new[] { $"{stable}_v1", stable })
            {
                Expect(view, shown, Texts(await QueryAsync(
                    $"SELECT DISTINCT _RowKey, [SHARED], [PLAIN_M09] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND ([SHARED] IS NOT NULL OR [PLAIN_M09] IS NOT NULL) ORDER BY 1, 2, 3")));
            }

            // The data set has one row a year: its sums are the numbers themselves.
            var dataset = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "PLAIN_M09");
            Expect("data set", shown, Texts(await QueryAsync(
                $"SELECT _RowKey, [Shared], [September] FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND ([Shared] IS NOT NULL OR [September] IS NOT NULL) ORDER BY 1, 2, 3")));

            Assert.True(wrong.Count == 0, string.Join(" | ", wrong));
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
