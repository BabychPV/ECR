using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>rpt-shared-value-once: which months the numbers of a year row come from, and the status they give it.</summary>
public sealed partial class ReportViewYearComputedTests
{
    /// <summary>
    /// September was not opened yet. The wide view shows in the row of January, in the column of every month, January's own result: it is not
    /// September's, and the year row has none. The same for a value typed for September beside January's: the page doesn't show it either.
    /// </summary>
    [Theory]
    [InlineData("K_M09")]
    [InlineData("N_M09")]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_month_without_a_table_has_no_value_of_another_month(string september)
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, lastMonth: 3, computed: true);
            await ChangeStableViewAsync(tpl, new()
            {
                ["K_M09"] = "CAST(CASE w.[_PeriodKey] WHEN 209901 THEN 30 WHEN 209903 THEN 31 END AS decimal(34, 16))",
                ["N_M09"] = "CAST(CASE w.[_PeriodKey] WHEN 209901 THEN 7 END AS decimal(34, 16))",
            });
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, september);

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((11m, (decimal?)null), ((decimal?)row[0], (decimal?)row[1]));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// September was not opened yet, and the table was monthly before it became a year sheet. A formula writes into the column of September
    /// in January too, or a person did: that number is never September's.
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData(TableLayoutKind.MonthsInRows, true)]
    [InlineData(TableLayoutKind.MonthsInRows, false)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task An_entered_month_that_a_formula_writes_has_no_number_of_another_month(TableLayoutKind? older, bool calculated)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            if (older is { } layout)
            {
                await AddVersionAsync(templateId, number: "1", layoutKind: layout);
            }

            var v = await AddMixedVersionAsync(templateId, computed: true, number: "2");
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await InstanceAsync(doc, 209901, v.TableId);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["SHARED"], 11, calculated: false);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["N_M09"], 7, calculated);
            await GenerateAsync(v.VersionId, routing: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((11m, (decimal?)null), ((decimal?)row[0], (decimal?)row[1]));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The column of September is typed in one version and calculated in the other. Nobody opened September: neither a value typed
    /// in January nor a stored result of January is September's, whichever version is the newer one.
    /// </summary>
    [Theory]
    [InlineData(CellDataType.Decimal, CellDataType.Calculated)]
    [InlineData(CellDataType.Calculated, CellDataType.Decimal)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_value_that_January_holds_for_an_unopened_month_is_in_no_version(CellDataType first, CellDataType second)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var documents = new Dictionary<CellDataType, long>();
            foreach (var (number, kind) in new[] { ("1", first), ("2", second) })
            {
                var v = await AddMixedVersionAsync(templateId, computed: true, number: number, september: kind);
                await SetLayoutAsync(v.VersionId, 1);
                var doc = documents[kind] = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
                await InstanceAsync(doc, 209901, v.TableId);
                await AddCellAsync(doc, v.TableId, 209901, v.Cols["K_M09"], 7, calculated: kind == CellDataType.Calculated);
                await GenerateAsync(v.VersionId, routing: false);
            }

            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "K_M09");

            var shown = (await QueryAsync($"SELECT _DocumentId, [September] FROM rpt.[{view}] WHERE _RowKey = N'R1'"))
                .ToDictionary(r => (long)r[0]!, r => (decimal?)r[1]);
            Assert.Equal(((decimal?)null, (decimal?)null), (shown[documents[CellDataType.Decimal]], shown[documents[CellDataType.Calculated]]));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>January has no table, a copy of its value stands in March: the row has no value of January, and March, draft or not, no say.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_copy_in_another_month_gives_neither_a_value_nor_a_status(int march)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 3, computed: true);
            await AddCellAsync(doc, v.TableId, 209903, v.Cols["N_M01"], 7, calculated: false);
            await StatesAsync(doc, v.TableId, (209903, march), (209909, 2));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09", shared: "N_M01");

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], [September], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((null, 5m, (byte)2), ((decimal?)row[0], (decimal?)row[1], (byte)row[2]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>
    /// A calculated total of the year is made of all its months with values, in any row of the table, also when the data set takes nothing but
    /// the total. March has no value, so its draft does not matter.
    /// </summary>
    [Theory]
    [InlineData("R1", 0, 0)]
    [InlineData("R1", 1, 1)]
    [InlineData("R1", 2, 2)]
    [InlineData("R2", 0, 0)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_total_of_the_year_has_the_lowest_status_of_the_months_it_sums(string total, int september, int expected)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, computed: true);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["Y_TOTAL"], 16, calculated: true, total);
            await StatesAsync(doc, v.TableId, (209901, 2), (209903, 0), (209909, september));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "K_M09", shared: "Y_TOTAL");

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'{total}'"));

            Assert.Equal((16m, (byte)expected), ((decimal?)row[0], (byte)row[1]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>A column taken from another sheet of the document: its months count for the status of the row as those of the table itself.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(2, 2)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task The_months_of_a_joined_table_count_for_the_status(int joined, int expected)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, computed: true);
            for (var month = 1; month <= 12; month++)
            {
                await InstanceAsync(doc, 209900 + month, v.OtherTableId);
            }

            await AddCellAsync(doc, v.OtherTableId, 209909, v.Cols["O_M09"], 8, calculated: false);
            await StatesAsync(doc, v.TableId, (209901, 2), (209909, 2));
            await StatesAsync(doc, v.OtherTableId, keep: true, (209901, 2), (209909, joined));
            var view = await PublishDatasetAsync(
                tpl, ReportDatasetSourceShape.Wide, "O_M09",
                join: new DatasetJoinSpec(
                    "other", ReportDatasetJoinKind.TemplateTable, new DatasetJoinTarget(Sheet: "S2", Table: "T2"), [new("_RowKey", "_RowKey")]));

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], [September], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((11m, 8m, (byte)expected), ((decimal?)row[0], (decimal?)row[1], (byte)row[2]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>Two joined tables: each is read as the table it names, so the months of the second one count too.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task The_months_of_the_second_of_two_joined_tables_count_for_the_status()
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, computed: true);
            for (var month = 1; month <= 12; month++)
            {
                await InstanceAsync(doc, 209900 + month, v.OtherTableId);
            }

            await AddCellAsync(doc, v.OtherTableId, 209909, v.Cols["O_M09"], 8, calculated: false);
            await StatesAsync(doc, v.TableId, (209901, 2), (209909, 2));
            await StatesAsync(doc, v.OtherTableId, keep: true, (209901, 2), (209909, 3));
            var view = await PublishDatasetAsync(
                tpl, ReportDatasetSourceShape.Wide, "O_M09",
                join: JoinedTable("other", "S2", "T2"), sharedFrom: JoinedTable("same", "S", "T"));

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], [September], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((11m, 8m, (byte)3), ((decimal?)row[0], (decimal?)row[1], (byte)row[2]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    private static DatasetJoinSpec JoinedTable(string alias, string sheet, string table)
        => new(alias, ReportDatasetJoinKind.TemplateTable, new DatasetJoinTarget(Sheet: sheet, Table: table), [new("_RowKey", "_RowKey")]);

    /// <summary>
    /// A data set was published with bounds inside a year while the template was monthly; then the template got a year version. The view is made
    /// again: one row a year with the months inside the bounds and what was entered for the whole year. A total of the year is not the number
    /// of the months asked for, so there is none.
    /// </summary>
    [Theory]
    [InlineData("SHARED", true, 11)]
    [InlineData("SHARED", false, null)] // a formula of the column writes it: a total of the year
    [InlineData("Y_TOTAL", true, null)]
    [Trait("Requirement", "area-f-owner-month-once")]
    public async Task Bounds_inside_a_year_give_the_months_inside_them_and_no_total(string shared, bool entered, int? expected)
    {
        try
        {
            // Entered: the only formula of SHARED is that of the cell in R2.
            var (tpl, v, doc) = await YearSheetAsync(layout: 0, firstMonth: 1, computed: true, sharedInR2: entered ? FormulaScope.Cell : null);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["Y_TOTAL"], 16, calculated: true);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["N_M01"], 7, calculated: false);
            var january = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M01", shared, from: 209901, to: 209906);
            var september = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09", shared, from: 209901, to: 209906);
            await SetLayoutAsync(v.VersionId, 1);
            await GenerateAsync(v.VersionId, routing: false);

            await using (var db = _sql.CreateContext())
            {
                var made = await new ReportDatasetViewGenerator(db).GenerateAsync(null, default);
                Assert.All(made.Where(r => r.ViewName == january || r.ViewName == september), r => Assert.Equal("Altered", r.Action));
            }

            foreach (var (view, month) in new[] { (january, (decimal?)7m), (september, null) })
            {
                var row = Assert.Single(await QueryAsync($"SELECT [Shared], [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));
                Assert.Equal(((decimal?)expected, month), ((decimal?)row[0], (decimal?)row[1]));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// Bounds from September to December leave out January, where a number common to the year is kept. The report shows it once, like the page of
    /// each of these months; the number of January itself is outside the bounds.
    /// </summary>
    [Fact]
    [Trait("Requirement", "area-f-owner-month-once")]
    public async Task Bounds_from_September_show_a_number_common_to_the_year_once()
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, computed: true, sharedInR2: FormulaScope.Cell);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["N_M01"], 7, calculated: false);
            await SetLayoutAsync(v.VersionId, 0);
            await GenerateAsync(v.VersionId, routing: false);
            var september = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09", from: 209909, to: 209912);
            var january = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M01", from: 209909, to: 209912);
            await SetLayoutAsync(v.VersionId, 1);
            await GenerateAsync(v.VersionId, routing: false);
            await using (var db = _sql.CreateContext())
            {
                await new ReportDatasetViewGenerator(db).GenerateAsync(null, default);
            }

            foreach (var (view, month) in new[] { (september, (decimal?)5m), (january, null) })
            {
                var sums = Assert.Single(await QueryAsync(
                    $"SELECT SUM([Shared]), SUM([September]) FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));
                Assert.Equal(((decimal?)11m, month), ((decimal?)sums[0], (decimal?)sums[1]));
            }
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The bounds begin in one year and end in another: the year between them lies inside whole, so its total is the number of the months asked for
    /// and stands, with the lowest status of these months. The year that the bounds cut has none.
    /// </summary>
    [Theory]
    [InlineData("Y_TOTAL", "R1")]
    [InlineData("SHARED", "R2")] // a formula of one cell
    [Trait("Requirement", "area-f-owner-month-once")]
    [Trait("Finding", "E13")]
    public async Task Bounds_over_a_whole_year_keep_its_total(string total, string rowKey)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, computed: true, sharedInR2: FormulaScope.Cell);
            await using (var db = _sql.CreateContext())
            {
                var projectId = await db.Documents.Where(d => d.Id == doc).Select(d => d.ProjectId).FirstAsync();
                for (byte month = 1; month <= 12; month++)
                {
                    var start = new DateOnly(2098, month, 1);
                    db.Periods.Add(new Period(projectId, PeriodKey.Create(2098, month), month, start, start.AddMonths(1).AddDays(-1)));
                }

                await db.SaveChangesAsync();
            }

            for (var month = 1; month <= 12; month++)
            {
                await InstanceAsync(doc, 209800 + month, v.TableId);
            }

            await AddCellAsync(doc, v.TableId, 209801, v.Cols[total], 16, calculated: true, rowKey);
            await AddCellAsync(doc, v.TableId, 209809, v.Cols["N_M09"], 16, calculated: false, rowKey);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols[total], 17, calculated: true, rowKey);
            await StatesAsync(doc, v.TableId, (209801, 2), (209809, 0));

            // Such bounds are refused for a year sheet; a data set has them from the time the template was monthly.
            await SetLayoutAsync(v.VersionId, 0);
            await GenerateAsync(v.VersionId, routing: false);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M01", total, from: 209706, to: 209906);
            await SetLayoutAsync(v.VersionId, 1);
            await GenerateAsync(v.VersionId, routing: false);
            await using (var db = _sql.CreateContext())
            {
                await new ReportDatasetViewGenerator(db).GenerateAsync(null, default);
            }

            var rows = await QueryAsync(
                $"SELECT _PeriodKey, [Shared], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'{rowKey}' ORDER BY _PeriodKey");

            Assert.Equal([(209801, (decimal?)16m), (209901, null)], rows.Select(r => ((int)r[0]!, (decimal?)r[1])));
            Assert.Equal((byte)0, (byte)rows[0][2]!);   // January is approved, September, a part of the total, is a draft
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync(209801);
        }
    }

    private async Task AddCellAsync(long documentId, int tableId, int period, int columnId, int value, bool calculated, string rowKey = "R1")
        => await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT {period}, r.Id, {columnId}, {tableId}, {value}, {(calculated ? 1 : 0)}
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
             WHERE ti.DocumentId = {documentId} AND ti.TableDefId = {tableId} AND ti.PeriodKey = {period} AND r.RowKey = N'{rowKey}'
            """);
}
