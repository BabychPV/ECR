using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-month-rows-by-field: a report that exists must not change by itself. Month columns with any other code (January, February) are split by
/// month only where the new column is taken; whoever reads "rows by month" as before gets the same rows and the same numbers.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// The expected numbers are those of the views before the change (this test is green without it too): the count of rows, and count, sum,
    /// minimum and average of a month column and of a shared one that has a 0. An empty cell stays empty, no row is added.
    /// </summary>
    [Theory]
    [InlineData(1, false, 2)]
    [InlineData(1, true, 6)]
    [InlineData(0, false, 4)]
    [InlineData(0, true, 12)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_data_set_that_exists_gives_the_same_rows_and_numbers(int layout, bool usualCodesToo, int rows)
    {
        try
        {
            var (tpl, doc) = await OtherCodesSheetAsync(layout, usualCodesToo);
            var dataSet = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.MonthRows, "January", shared: "ANN");

            const string Numbers = "COUNT([{0}]), SUM([{0}]), MIN([{0}]), AVG([{0}])";
            foreach (var (view, month, shared) in new[] { (dataSet, "September", "Shared"), (Sanitize($"v_{tpl}_S_T_m"), "January", "ANN") })
            {
                var row = Assert.Single(await QueryAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"SELECT COUNT(*), {string.Format(CultureInfo.InvariantCulture, Numbers, month)}, {string.Format(CultureInfo.InvariantCulture, Numbers, shared)} FROM rpt.[{view}] WHERE _DocumentId = {doc}")));
                var shown = row.Select(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture).ToString("0.##", CultureInfo.InvariantCulture));

                Assert.Equal($"{rows} | 1 2 2 2 | 2 4 0 2", string.Join(' ', shown.Take(1)) + " | " + string.Join(' ', shown.Skip(1).Take(4)) + " | " + string.Join(' ', shown.Skip(5)));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A data set that takes the new column (the code of the table) gets each month in its own row: 2 of January, 5 of February.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_data_set_that_takes_the_new_column_has_a_row_for_each_month(int layout)
    {
        try
        {
            var (tpl, doc) = await OtherCodesSheetAsync(layout, usualCodesToo: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.MonthRows, "T", shared: "ANN");

            var shown = (await QueryAsync(
                    $"SELECT _Month, SUM([September]), SUM([Shared]) FROM rpt.[{view}] WHERE _DocumentId = {doc} GROUP BY _Month ORDER BY _Month"))
                .Select(r => (Convert.ToInt32(r[0], CultureInfo.InvariantCulture), (decimal?)r[1], (decimal?)r[2]));

            Assert.Equal([(0, null, 4m), (1, 2m, null), (2, 5m, null)], shown);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>January and February with a table each: 2 and 5 in the columns of their months, 4 and 0 shared.</summary>
    private async Task<(string Template, long Document)> OtherCodesSheetAsync(int layout, bool usualCodesToo)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var ids = new Dictionary<string, int>();
        int versionId, tableId;
        await using (var db = _sql.CreateContext())
        {
            var version = new TemplateVersion(templateId, "1", 1, Now);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            _versions.Add(versionId = version.Id);
            var sheet = new SheetDef(versionId, EcrCode.Create("S"), Name("S"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            tableId = table.Id;
            var columns = new List<ColumnDef>();
            foreach (var (code, month) in new (string, byte?)[] { ("January", 1), ("February", 2), ("ANN", null), ("QTY_M01", 1), ("QTY_M02", 2) })
            {
                if (code.StartsWith("QTY", StringComparison.Ordinal) && !usualCodesToo)
                {
                    continue;
                }

                var column = new ColumnDef(tableId, EcrCode.Create(code), Name(code), columns.Count + 1, CellDataType.Decimal);
                if (month is not null)
                {
                    column.SetMonth(true, month);
                }

                columns.Add(column);
            }

            db.ColumnDefs.AddRange(columns);
            db.RowDefs.AddRange(
                new RowDef(tableId, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item), new RowDef(tableId, RowKey.Create("R2"), 2, Name("R2"), RowKind.Item));
            await db.SaveChangesAsync();
            version.Publish(1, Now);
            await db.SaveChangesAsync();
            columns.ForEach(c => ids[c.Code] = c.Id);
        }

        await SetLayoutAsync(versionId, layout);
        var doc = await NewDocumentAsync(versionId, PeriodKind.Monthly);
        await InstanceAsync(doc, 209901, tableId);
        await InstanceAsync(doc, 209902, tableId);
        await AddCellAsync(doc, tableId, 209901, ids["January"], 2, calculated: false);
        await AddCellAsync(doc, tableId, 209902, ids["February"], 5, calculated: false);
        await AddCellAsync(doc, tableId, 209901, ids["ANN"], 4, calculated: false);
        await AddCellAsync(doc, tableId, 209901, ids["ANN"], 0, calculated: false, "R2");
        await GenerateAsync(versionId, routing: false);
        return (tpl, doc);
    }
}
