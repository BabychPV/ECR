using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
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
