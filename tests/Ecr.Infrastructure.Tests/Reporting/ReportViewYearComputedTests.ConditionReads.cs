// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.ConditionReads.cs
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>rpt-wide-view-wrong-month: the price of the owner month's number when a binding of the table has a condition.</summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// The condition is judged once per row of the year, not once per row and month: 300 rows in twelve months, two documents, one of them
    /// asked for. Every row shows September's number, and the pages stay near those of the binding without a condition.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-wrong-month")]
    public async Task A_condition_of_a_binding_is_read_once_for_the_year()
    {
        const int added = 298;
        var numbers = $"SELECT TOP ({added}) ROW_NUMBER() OVER (ORDER BY o.object_id, o.column_id) + 2 AS [value] FROM sys.all_columns AS o ORDER BY 1";
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var asked = 0L;
            foreach (var _ in new[] { 1, 2 })
            {
                asked = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
                var rows = new Dictionary<int, (long Instance, long R1, long R2)>();
                for (var period = 209901; period <= 209912; period++)
                {
                    rows[period] = await InstanceAsync(asked, period, v.TableId);
                }

                await SeedCalcAsync(asked, v, rows);
                await ExecuteAsync($"""
                    INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                    SELECT ti.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, ti.Id, CONCAT(N'X', n.[value]), n.[value], SYSUTCDATETIME()
                      FROM doc.TableInstance AS ti CROSS JOIN ({numbers}) AS n
                     WHERE ti.DocumentId = {asked} AND ti.PeriodKey BETWEEN 209901 AND 209912;
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    SELECT r.PeriodKey, r.Id, {v.Cols["A"]}, {v.TableId}, 7, 0
                      FROM doc.TableRow AS r JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                     WHERE ti.DocumentId = {asked} AND ti.PeriodKey = 209901;
                    INSERT INTO calc.CalculationResult
                        (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
                    SELECT cr.PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId,
                           cr.TableInstanceId, CONCAT(N'X', n.[value]), cr.OutputCode, cr.Value, cr.UnitId, cr.Kind
                      FROM calc.CalculationResult AS cr CROSS JOIN ({numbers}) AS n
                     WHERE cr.DocumentId = {asked} AND cr.PeriodKey IN (209903, 209909);
                    """);
            }

            // The text of the number as the matching rule writes it: the scale of the column.
            var seven = (string)(await QueryAsync(
                $"SELECT TOP (1) CONVERT(nvarchar(64), ValueNumeric) FROM doc.CellValue WHERE PeriodKey = 209901 AND ColumnDefId = {v.Cols["A"]}")).Single()[0]!;
            foreach (var view in new[] { Sanitize($"v_{tpl}_S_T_v1"), Sanitize($"v_{tpl}_S_T") })
            {
                var query = $"SELECT COUNT([K_M09]) FROM rpt.[{view}] WHERE _DocumentId = {asked} AND [K_M09] = 90";
                await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{}}' WHERE TableDefId = {v.TableId}");
                await GenerateAsync(v.VersionId, routing: false);
                var plain = await PagesAsync(query);

                await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{\"{v.Cols["A"]}\":\"{seven}\"}}' WHERE TableDefId = {v.TableId}");
                await GenerateAsync(v.VersionId, routing: false);
                var conditional = await PagesAsync(query);

                var report = $"{view.Replace(tpl, "T", StringComparison.Ordinal)}: without a condition {plain}, with one {conditional}";
                Assert.True(plain.Rows == 12 * (added + 1) && conditional.Rows == 12 * (added + 1), report);
                Assert.True(conditional.Pages <= (2 * plain.Pages) + (10 * added), report);
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }
}
