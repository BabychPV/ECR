using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>Months in rows and the rule about rows added after an approval, in one report.</summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// March is approved, and its copies of the rows were made afterwards. In a year table with its months in rows they are not late: the row
    /// is kept in January and shown in March as before. The approval changes no row and no number in any of the reports.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [Trait("Requirement", "rpt-late-rows")]
    public async Task A_row_kept_in_January_is_not_late_for_an_approved_March()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddRowMonthVersionAsync(templateId, rowMonths: true);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var january = await InstanceAsync(doc, 209901, v.TableId);
            var march = await InstanceAsync(doc, 209903, v.TableId);
            Assert.True(march.R1 > january.R2 && march.R2 > january.R2);
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209901, {january.R1}, {v.Cols["TYPED"]}, {v.TableId}, 3, 0),
                       (209901, {january.R2}, {v.Cols["CALC"]}, {v.TableId}, 6, 1),
                       (209903, {march.R1}, {v.Cols["TYPED"]}, {v.TableId}, 4, 0)
                """);
            await GenerateAsync(v.VersionId, routing: false);

            string[] reports =
            [
                $"SELECT _PeriodKey, _RowKey, [TYPED], [CALC] FROM rpt.[{Sanitize($"v_{tpl}_S_T_v1")}] WHERE _DocumentId = {doc} ORDER BY 1, 2",
                $"SELECT _PeriodKey, _RowKey, [TYPED], [CALC] FROM rpt.[{Sanitize($"v_{tpl}_S_T")}] WHERE _DocumentId = {doc} ORDER BY 1, 2",
                $"SELECT PeriodKey, RowKey, ColumnCode, ValueNumeric FROM rpt.v_DocumentCells WHERE DocumentId = {doc} ORDER BY 1, 2, 3",
            ];
            var before = new List<IReadOnlyList<object?[]>>();
            foreach (var report in reports)
            {
                before.Add(await QueryAsync(report));
                Assert.Contains(before[^1], row => (int)row[0]! == (report.Contains("v_DocumentCells", StringComparison.Ordinal) ? 209901 : 209903));
            }

            await StatesAsync(doc, v.TableId, (209903, 2));
            await ExecuteAsync($"UPDATE wf.ApprovalState SET ApprovedRowMark = {january.R2} WHERE DocumentId = {doc} AND PeriodKey = 209903");

            for (var i = 0; i < reports.Length; i++)
            {
                Assert.Equal(before[i].Select(row => string.Join('|', row)), (await QueryAsync(reports[i])).Select(row => string.Join('|', row)));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
