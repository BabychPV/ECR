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
    [InlineData(0, true, 8)] // not 12: January and February no longer have empty rows from each other's sheets
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_data_set_that_exists_gives_the_same_rows_and_numbers(int layout, bool usualCodesToo, int rows)
    {
        try
        {
            var (tpl, doc) = await OtherCodesSheetAsync(layout, usualCodesToo);
            var dataSet = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.MonthRows, "January", shared: "ANN");

            static string Numbers(string column) => $"COUNT([{column}]), SUM([{column}]), MIN([{column}]), AVG([{column}])";

            foreach (var (view, month, shared) in new[] { (dataSet, "September", "Shared"), (Sanitize($"v_{tpl}_S_T_m"), "January", "ANN") })
            {
                var row = Assert.Single(await QueryAsync(
                    $"SELECT COUNT(*), {Numbers(month)}, {Numbers(shared)} FROM rpt.[{view}] WHERE _DocumentId = {doc}"));
                var shown = row.Select(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture).ToString("0.##", CultureInfo.InvariantCulture)).ToList();

                Assert.Equal($"{view}: {rows} 1 2 2 2 2 4 0 2", $"{view}: {string.Join(' ', shown)}");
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

    /// <summary>
    /// A later version may only add names. The first one gives January and February as "T" (the code of the table), the second would name them
    /// otherwise: by a link, not at all beside a second value, or it no longer has them as months. "T" stays, for documents of both versions.
    /// </summary>
    [Theory]
    [InlineData("link")]
    [InlineData("second value")]
    [InlineData("no months")]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_name_once_published_stays_when_a_later_version_names_the_months_otherwise(string change)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var first = await AddMonthCodesVersionAsync(templateId, "1", [("January", 1), ("February", 2)], link: null);
            var old = await MonthCodesDocumentAsync(first);
            await GenerateAsync(first.VersionId, routing: false);
            var view = Sanitize($"v_{tpl}_S_T") + "_mm";
            Assert.Equal((2m, 5m), await JanuaryFebruaryAsync(view, old));

            var second = await AddMonthCodesVersionAsync(
                templateId,
                "2",
                change switch
                {
                    "second value" => [("January", 1), ("February", 2), ("January2", 1), ("February2", 2)],
                    "no months" => [("January", null), ("February", null)],
                    _ => [("January", 1), ("February", 2)],
                },
                change == "link" ? "Density" : null);
            var current = await MonthCodesDocumentAsync(second);
            await GenerateAsync(second.VersionId, routing: false);

            Assert.Equal((2m, 5m), await JanuaryFebruaryAsync(view, old));
            Assert.Equal((2m, 5m), await JanuaryFebruaryAsync(view, current));
            if (change == "link")
            {
                Assert.Equal((2m, 5m), await JanuaryFebruaryAsync(view, old, "Density"));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// "T" is January and February of the first version. The third one has only the second value, which alone would be "T" too: it is not,
    /// because the second version has both, and one column would then show now the one, now the other.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-month-rows-by-field")]
    public async Task A_name_is_not_given_to_a_second_value()
    {
        try
        {
            var (templateId, _) = await NewTemplateAsync();
            var ids = new List<int>();
            foreach (var (number, columns) in new (string, (string, byte?)[])[]
                     {
                         ("1", [("January", 1), ("February", 2)]),
                         ("2", [("January", 1), ("February", 2), ("January2", 1), ("February2", 2)]),
                         ("3", [("January2", 1), ("February2", 2)]),
                     })
            {
                ids.Add((await AddMonthCodesVersionAsync(templateId, number, columns, link: null)).TableId);
            }

            var names = (await QueryAsync($"SELECT Code, Name FROM rpt.fn_MonthNames(N'[{string.Join(',', ids)}]') ORDER BY Code"))
                .Select(r => $"{r[0]}={r[1]}");

            Assert.Equal(["February=T", "January=T"], names);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    private async Task<(decimal?, decimal?)> JanuaryFebruaryAsync(string view, long document, string column = "T")
    {
        var row = Assert.Single(await QueryAsync(
            $"SELECT SUM(CASE WHEN _Month = 1 THEN [{column}] END), SUM(CASE WHEN _Month = 2 THEN [{column}] END) FROM rpt.[{view}] WHERE _DocumentId = {document}"));
        return ((decimal?)row[0], (decimal?)row[1]);
    }

    /// <summary>2 of January and 5 of February, each in its month.</summary>
    private async Task<long> MonthCodesDocumentAsync(Version version)
    {
        var doc = await NewDocumentAsync(version.VersionId, PeriodKind.Monthly);
        await InstanceAsync(doc, 209901, version.TableId);
        await InstanceAsync(doc, 209902, version.TableId);
        await AddCellAsync(doc, version.TableId, 209901, version.Cols["January"], 2, calculated: false);
        await AddCellAsync(doc, version.TableId, 209902, version.Cols["February"], 5, calculated: false);
        return doc;
    }

    /// <summary>January and February: 2 and 5 in the columns of their months, 4 and 0 shared.</summary>
    private async Task<(string Template, long Document)> OtherCodesSheetAsync(int layout, bool usualCodesToo)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        (string, byte?)[] columns = [("January", 1), ("February", 2), ("ANN", null)];
        var version = await AddMonthCodesVersionAsync(
            templateId, "1", usualCodesToo ? [.. columns, ("QTY_M01", 1), ("QTY_M02", 2)] : columns, link: null);
        await SetLayoutAsync(version.VersionId, layout);
        var doc = await MonthCodesDocumentAsync(version);
        await AddCellAsync(doc, version.TableId, 209901, version.Cols["ANN"], 4, calculated: false);
        await AddCellAsync(doc, version.TableId, 209901, version.Cols["ANN"], 0, calculated: false, "R2");
        await GenerateAsync(version.VersionId, routing: false);
        return (tpl, doc);
    }

    private async Task<Version> AddMonthCodesVersionAsync(int templateId, string number, (string Code, byte? Month)[] codes, string? link)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var columns = new List<ColumnDef>();
        foreach (var (code, month) in codes)
        {
            var column = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), columns.Count + 1, CellDataType.Decimal);
            if (month is not null)
            {
                column.SetMonth(true, month);
            }

            columns.Add(column);
        }

        db.ColumnDefs.AddRange(columns);
        db.RowDefs.AddRange(
            new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item), new RowDef(table.Id, RowKey.Create("R2"), 2, Name("R2"), RowKind.Item));
        await db.SaveChangesAsync();
        if (link is not null)
        {
            db.MonthInputAliases.AddRange(columns.Where(c => c.MonthNumber is not null).Select(c => new MonthInputAlias(table.Id, link, c.MonthNumber!.Value, c.Id)));
        }

        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal));
    }
}
