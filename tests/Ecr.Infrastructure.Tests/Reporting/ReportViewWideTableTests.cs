// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewWideTableTests.cs
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>One database for the class: wide templates do not slow down the tests that build the views of every template.</summary>
public sealed class WideTableDatabase : IAsyncLifetime
{
    public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_widerow");

    public Task InitializeAsync() => Sql.InitializeAsync();

    public Task DisposeAsync() => Sql.DisposeAsync();
}

/// <summary>
/// rpt-wide-view-row-size: SQL Server groups and sorts rows of at most 8,060 bytes (error 8618). A report that takes every column of a wide
/// table gets its numbers all the same: from the view, the data set, the rows by month and the preview. Without the blocks each is 8618.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class ReportViewWideTableTests(WideTableDatabase database) : IClassFixture<WideTableDatabase>
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerFixture _sql = database.Sql;

    private sealed record Version(int VersionId, int TableId, Dictionary<string, int> Cols);

    private sealed record WideColumn(string Code, CellDataType Type, byte? Month = null);

    /// <summary>
    /// A year in one row, twelve columns a quantity: entered, by formula and calculated in turn. Up to 352 numbers fit the row the view gives;
    /// with more the data set reads the view beside.
    /// </summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(15, false)]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(58, true)]
    public async Task A_year_sheet_gives_all_its_columns_at_once(int groups, bool beside)
    {
        var columns = Enumerable.Range(1, groups).SelectMany(g => Enumerable.Range(1, 12)
            .Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        for (var month = 1; month <= 12; month++)
        {
            await SeedPeriodAsync(doc, v, methodology, 209900 + month, columns.Where(c => c.Month == month).ToList(), expected);
        }

        await GenerateAsync(v.VersionId, routing: false);

        var stable = Sanitize($"v_{tpl}_S_T");
        Assert.Equal(beside, await ExistsAsync(stable + "_b"));
        foreach (var view in new[] { stable, stable + "_v1" })
        {
            var rows = await NamedAsync($"SELECT * FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _PeriodKey IN (209901, 209907)");
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Same(expected, row));
            Assert.Equal(
                [(columns.Count, "decimal", (byte)34, (byte)16)],
                (await QueryAsync($"SELECT COUNT(*), TYPE_NAME(user_type_id), [precision], scale FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]') AND name LIKE N'G__[_]M__' GROUP BY user_type_id, [precision], scale"))
                    .Select(r => ((int)r[0]!, (string)r[1]!, (byte)r[2]!, (byte)r[3]!)));
        }

        var (revision, dataset) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns);
        var year = Assert.Single(await NamedAsync($"SELECT * FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));
        Same(expected, year);
        Assert.Equal(beside, (await DefinitionAsync(dataset)).Contains($"[{stable}_b]", StringComparison.Ordinal));
        Same(expected, Assert.Single(await PreviewRowsAsync(revision, doc), r => (string)r["_RowKey"]! == "R1"));

        // Rows by month over the same wide view: each month its own numbers.
        var months = await NamedAsync($"SELECT * FROM rpt.[{stable}_m] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _Month BETWEEN 1 AND 12");
        Assert.Equal(12, months.Count);
        foreach (var row in months)
        {
            for (var g = 1; g <= groups; g++)
            {
                Assert.Equal(YearNumber(YearCode(g, Convert.ToInt32(row["_Month"], CultureInfo.InvariantCulture))), row[string.Create(CultureInfo.InvariantCulture, $"G{g:00}")]);
            }
        }
    }

    /// <summary>
    /// A year table whose older template version had a sheet for each month: the view over both versions takes every number from its own month,
    /// which makes its rows wide. Every column of it is read at once, as before it did so.
    /// </summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    public async Task A_year_sheet_with_an_older_version_of_another_layout_gives_all_its_columns_at_once(TableLayoutKind older)
    {
        const int Groups = 29;
        var columns = Enumerable.Range(1, Groups).SelectMany(g => Enumerable.Range(1, 12)
            .Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        // A view of a layout without months in columns holds 250 columns at most: the older version has fewer, as a sheet for one month does.
        var first = await AddColumnsVersionAsync(templateId, older, columns.Take(200).ToList());
        var year = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns, number: "2");
        await SetLayoutAsync(year.VersionId, 1);
        var doc = await NewDocumentAsync(year.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(year, columns);
        var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        for (var month = 1; month <= 12; month++)
        {
            await SeedPeriodAsync(doc, year, methodology, 209900 + month, columns.Where(c => c.Month == month).ToList(), expected);
        }

        await GenerateAsync(first.VersionId, routing: false);
        await GenerateAsync(year.VersionId, routing: false);

        var stable = Sanitize($"v_{tpl}_S_T");
        var unreadable = new List<string>();
        foreach (var view in new[] { stable, stable + "_v2" })
        {
            try
            {
                var rows = await NamedAsync($"SELECT * FROM rpt.[{view}] WHERE _RowKey = N'R1' AND _PeriodKey IN (209901, 209907)");
                Assert.Equal(2, rows.Count);
                Assert.All(rows, row => Same(expected, row));
            }
            catch (SqlException e)
            {
                unreadable.Add($"{(view == stable ? "over all versions" : "of the version")}: {e.Number} {e.Message}");
            }
        }

        Assert.True(unreadable.Count == 0, string.Join("; ", unreadable));
    }

    /// <summary>Other tables: a row a month and a year in one row, other widths (dates, texts, flags beside the numbers), numbers with a text result,
    /// and bindings with a condition, which the views read in another way.</summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(TableLayoutKind.PerPeriodInstance, 0, 209905, 215, 10, 10, 4, 2, false)]
    [InlineData(TableLayoutKind.MonthsInColumns, 1, 209901, 300, 60, 40, 30, 10, false)]
    [InlineData(TableLayoutKind.PerPeriodInstance, 0, 209905, 215, 10, 10, 4, 2, true)]
    [InlineData(TableLayoutKind.MonthsInColumns, 1, 209901, 300, 60, 40, 30, 10, true)]
    public async Task A_sheet_of_mixed_columns_gives_all_its_columns_at_once(
        TableLayoutKind kind, int layout, int period, int calculated, int entered, int dates, int texts, int flags, bool condition)
    {
        var columns = Codes("K", calculated, CellDataType.Calculated).Concat(Codes("E", entered, CellDataType.Decimal)).Concat(Codes("D", dates, CellDataType.Date))
            .Concat(Codes("S", texts, CellDataType.String)).Concat(Codes("B", flags, CellDataType.Bool)).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, kind, columns);
        await SetLayoutAsync(v.VersionId, layout);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        var expected = columns.ToDictionary(c => c.Code, MixedValue, StringComparer.Ordinal);
        if (condition)
        {
            await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{\"{v.Cols["S001"]}\":\"text 1\"}}' WHERE TableDefId = {v.TableId}");
        }

        expected["K007"] = "not measured";   // a calculation may answer with a text: it stands in K007_Text, the number is empty
        expected["E003"] = "n/a";            // a text in the cell of an entered number: the number is empty, not 0 and not the neighbour's
        await SeedPeriodAsync(doc, v, methodology, period, columns, expected);
        await GenerateAsync(v.VersionId, routing: false);
        expected["K007"] = null;
        expected["K007_Text"] = "not measured";
        expected["E003"] = null;
        expected["K001_Text"] = null;

        var stable = Sanitize($"v_{tpl}_S_T");
        foreach (var view in new[] { stable, stable + "_v1" })
        {
            Assert.Contains("(m.Slot - 1) / 10", await DefinitionAsync(view), StringComparison.Ordinal);   // ten numbers a block while the row has room
            Same(expected, Assert.Single(await NamedAsync($"SELECT * FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _PeriodKey = {period}")));
        }
    }

    /// <summary>
    /// Two results of one calculation that contradict each other give no number. Such a value is empty in every view, never 0, and where the cell
    /// has a number of its own that one is shown - with the numbers in blocks and without, with a condition on the calculation and without.
    /// </summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(TableLayoutKind.MonthsInColumns, 24, false, false)]
    [InlineData(TableLayoutKind.MonthsInColumns, 24, false, true)]
    [InlineData(TableLayoutKind.MonthsInColumns, 180, true, false)]
    [InlineData(TableLayoutKind.MonthsInColumns, 180, true, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, 24, false, false)]
    [InlineData(TableLayoutKind.PerPeriodInstance, 24, false, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, 240, true, false)]
    [InlineData(TableLayoutKind.PerPeriodInstance, 240, true, true)]
    public async Task A_result_without_a_number_shows_the_number_of_the_cell_or_nothing(TableLayoutKind kind, int count, bool blocks, bool condition)
    {
        var year = kind == TableLayoutKind.MonthsInColumns;
        var columns = Enumerable.Range(0, count).Select(i => new WideColumn(YearCode((i / 12) + 1, (i % 12) + 1), CellDataType.Calculated, year ? (byte)((i % 12) + 1) : null)).ToList();
        columns.Add(new WideColumn("KEY", CellDataType.String));
        var (empty, kept) = (YearCode(1, 5), YearCode(1, 6));
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, kind, columns);
        await SetLayoutAsync(v.VersionId, year ? 1 : 0);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        if (condition)
        {
            await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{\"{v.Cols["KEY"]}\":\"text 1\"}}' WHERE TableDefId = {v.TableId}");
        }

        var expected = columns.ToDictionary(c => c.Code, c => c.Code == "KEY" ? "text 1" : (object?)YearNumber(c.Code), StringComparer.Ordinal);
        for (var month = 1; month <= (year ? 12 : 1); month++)
        {
            await SeedPeriodAsync(doc, v, methodology, 209900 + month, year ? columns.Where(c => c.Month == month || (month == 1 && c.Month is null)).ToList() : columns, expected);
        }

        await ExecuteAsync($"""
            INSERT INTO calc.CalculationResult
                (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value + 1, UnitId, Kind
              FROM calc.CalculationResult WHERE MethodologyVersionId = {methodology} AND OutputCode IN (N'O_{empty}', N'O_{kept}');
            IF @@ROWCOUNT <> 2 THROW 50000, N'the second results are not there', 1;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT r.PeriodKey, r.Id, {v.Cols[kept]}, {v.TableId}, 7.5, 1
              FROM doc.TableRow AS r JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
             WHERE ti.DocumentId = {doc} AND r.RowKey = N'R1' AND r.PeriodKey = {(year ? 209906 : 209901)};
            IF @@ROWCOUNT <> 1 THROW 50000, N'the cell is not there', 1;
            """);
        expected[empty] = null;
        expected[kept] = 7.5m;

        await GenerateAsync(v.VersionId, routing: false);
        var stable = Sanitize($"v_{tpl}_S_T");
        foreach (var view in new[] { stable, stable + "_v1" })
        {
            Assert.True(blocks == (await DefinitionAsync(view)).Contains("(m.Slot - 1) / ", StringComparison.Ordinal), $"{view}: blocks expected {blocks}");
            var rows = await NamedAsync($"SELECT * FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _PeriodKey IN (209901, 209905, 209906)");
            Assert.Equal(year ? 3 : 1, rows.Count);
            Assert.All(rows, row => Same(expected, row));
        }

        if (!year)
        {
            return;
        }

        var months = (await NamedAsync($"SELECT * FROM rpt.[{stable}_m] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _Month IN (4, 5, 6)"))
            .ToDictionary(r => Convert.ToInt32(r["_Month"], CultureInfo.InvariantCulture), r => r["G01"]);
        Assert.Equal(new object?[] { YearNumber(YearCode(1, 4)), null, 7.5m }, new[] { months[4], months[5], months[6] });
        var (revision, dataset) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns.Where(c => c.Type == CellDataType.Calculated).ToList());
        expected.Remove("KEY");
        Same(expected, Assert.Single(await NamedAsync($"SELECT * FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'")));
        Same(expected, Assert.Single(await PreviewRowsAsync(revision, doc), r => (string)r["_RowKey"]! == "R1"));
    }

    /// <summary>
    /// Only a view whose row would not fit pays for the blocks: the last table that fits keeps its columns apart, one column more goes in blocks,
    /// and both are read whole. Where the border is follows from the bytes a column takes in all layers of the view, not from a number of columns.
    /// </summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(CellDataType.Decimal, 2, 0)]      // own cell, owner's cell
    [InlineData(CellDataType.Calculated, 4, 0)]   // own cell, owner's cell, two results; a month column gives no text, so its text is in no row
    public async Task Numbers_go_in_blocks_from_the_first_column_that_does_not_fit(CellDataType type, int layers, int texts)
    {
        var bytes = Convert.ToInt32((await QueryAsync("SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID(N'doc.CellValue') AND name = N'ValueNumeric'"))[0][0], CultureInfo.InvariantCulture);
        var last = (8060 - 600) / ((bytes * layers) + (2 * texts));
        foreach (var (count, blocks) in new[] { (last, false), (last + 1, true) })
        {
            var columns = Enumerable.Range(0, count).Select(i => new WideColumn(YearCode((i / 12) + 1, (i % 12) + 1), type, (byte)((i % 12) + 1))).ToList();
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            var methodology = await BindAsync(v, columns);
            var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
            for (var month = 1; month <= 12; month++)
            {
                await SeedPeriodAsync(doc, v, methodology, 209900 + month, columns.Where(c => c.Month == month).ToList(), expected);
            }

            await GenerateAsync(v.VersionId, routing: false);
            var stable = Sanitize($"v_{tpl}_S_T");
            foreach (var view in new[] { stable, stable + "_v1" })
            {
                Assert.True(blocks == (await DefinitionAsync(view)).Contains("(m.Slot - 1) / ", StringComparison.Ordinal), $"{view}: {count} columns of {bytes} bytes, blocks expected {blocks}");
                Same(expected, Assert.Single(await NamedAsync($"SELECT * FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' AND _PeriodKey = 209901")));
            }
        }
    }

    /// <summary>The view beside goes with the columns that made it necessary, and a second run changes nothing.</summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    public async Task The_view_beside_is_made_kept_and_dropped_with_its_view()
    {
        var columns = Enumerable.Range(1, 41).SelectMany(g => Enumerable.Range(1, 12).Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var beside = Sanitize($"v_{tpl}_S_T") + "_b";
        await GenerateAsync(v.VersionId, routing: false);
        Assert.True(await ExistsAsync(beside));
        Assert.Equal(columns.Count, await SlotsAsync(beside));
        var made = await ModifiedAsync(beside);

        await GenerateAsync(v.VersionId, routing: false);
        Assert.Equal(made, await ModifiedAsync(beside));

        // One column retired: another view and another map, together.
        await RetireAsync(v, true, $"Id = {v.Cols[YearCode(1, 1)]}");
        await GenerateAsync(v.VersionId, routing: false);
        Assert.NotEqual(made, await ModifiedAsync(beside));
        Assert.Equal(columns.Count - 1, await SlotsAsync(beside, gone: 0));
        Assert.Equal(1, await SlotsAsync(beside, gone: 1));

        await RetireAsync(v, true, $"TableDefId = {v.TableId} AND CAST(SUBSTRING(Code, 2, 2) AS int) > 5");
        await GenerateAsync(v.VersionId, routing: false);
        Assert.False(await ExistsAsync(beside));
        Assert.Equal(0, await SlotsAsync(beside));

        // A view of somebody else with that name is left alone.
        await RetireAsync(v, false, $"TableDefId = {v.TableId}");
        await ExecuteAsync($"CREATE VIEW rpt.[{beside}] AS SELECT 1 AS Mine");
        await GenerateAsync(v.VersionId, routing: false);
        Assert.Equal("Mine", Assert.Single(await QueryAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{beside}]')"))[0]);
        await ExecuteAsync($"DROP VIEW rpt.[{beside}]");
    }

    /// <summary>
    /// The stable views change first and the data sets later, or never when the views are made by hand. A data set made before reads its own
    /// numbers all the same: its text says in which place of a block a number stands, so a place belongs to its column for ever.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    public async Task A_data_set_made_before_the_views_changed_reads_its_own_numbers()
    {
        var (v, doc, columns, expected, beside, dataset) = await PublishedYearAsync();
        var mine = $"SELECT * FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'";
        Same(expected, Assert.Single(await NamedAsync(mine)));
        var text = await DefinitionAsync(dataset);

        // Added in January (more than a block has left), then one in the middle of the year.
        await AddMonthColumnsAsync(v, 1, 50, 25);
        await AddMonthColumnsAsync(v, 6, 50, 1);
        await StableOnlyAsync(v);
        Assert.Equal(columns.Count + 26, await SlotsAsync(beside));
        Same(expected, Assert.Single(await NamedAsync(mine)));

        // The first of its group retired, and later another one added: the empty place is not given to it.
        var gone = YearCode(1, 1);
        Assert.NotNull(expected[gone]);
        expected[gone] = null;
        await RetireAsync(v, true, $"Id = {v.Cols[gone]}");
        await StableOnlyAsync(v);
        Same(expected, Assert.Single(await NamedAsync(mine)));
        await AddMonthColumnsAsync(v, 1, 80, 1);
        await StableOnlyAsync(v);
        Same(expected, Assert.Single(await NamedAsync(mine)));
        Assert.Equal(text, await DefinitionAsync(dataset));

        // A data set of today has the new ones too.
        var today = columns.Where(c => c.Code != gone).Concat(
            [.. Enumerable.Range(50, 25).Append(80).Select(g => new WideColumn(YearCode(g, 1), CellDataType.Decimal, 1)), new WideColumn(YearCode(50, 6), CellDataType.Decimal, 6)]).ToList();
        var numbers = today.ToDictionary(
            c => c.Code, c => int.Parse(c.Code[1..3], CultureInfo.InvariantCulture) is var g && g >= 50 ? (object?)(-1000m - g) : expected[c.Code], StringComparer.Ordinal);
        var template = (await QueryAsync($"SELECT t.Code FROM cfg.Template AS t JOIN cfg.TemplateVersion AS tv ON tv.TemplateId = t.Id WHERE tv.Id = {v.VersionId}"))[0][0] as string;
        var (_, latest) = await PublishColumnsAsync(template!, ReportDatasetSourceShape.Wide, today);
        Same(numbers, Assert.Single(await NamedAsync($"SELECT * FROM rpt.[{latest}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'")));
    }

    /// <summary>Fewer columns make smaller blocks of the view; those made before keep their places, also where they hold more than that.</summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    public async Task Places_stay_when_the_blocks_get_smaller()
    {
        var columns = Enumerable.Range(1, 75).SelectMany(g => Enumerable.Range(1, 12).Select(m => new WideColumn(YearCode(g, m), CellDataType.Calculated, (byte)m))).ToList();
        var read = columns.Where(c => int.Parse(c.Code[1..3], CultureInfo.InvariantCulture) > 35).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        var expected = read.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        for (var month = 1; month <= 12; month++)
        {
            await SeedPeriodAsync(doc, v, methodology, 209900 + month, read.Where(c => c.Month == month).ToList(), expected);
        }

        var stable = Sanitize($"v_{tpl}_S_T");
        await StableOnlyAsync(v, routing: 1);
        Assert.Contains("(m.Slot - 1) / 20", await DefinitionAsync(stable), StringComparison.Ordinal);
        var (_, dataset) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, read);
        var mine = $"SELECT * FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'";
        Same(expected, Assert.Single(await NamedAsync(mine)));

        await RetireAsync(v, true, $"TableDefId = {v.TableId} AND CAST(SUBSTRING(Code, 2, 2) AS int) <= 25");
        await AddMonthColumnsAsync(v, 1, 80, 2);
        await StableOnlyAsync(v, routing: 1);
        Assert.Contains("(m.Slot - 1) / 10", await DefinitionAsync(stable), StringComparison.Ordinal);
        Same(expected, Assert.Single(await NamedAsync(mine)));
    }

    /// <summary>Where the places cannot stay, the data set made before fails and is named as not current; made again it is right.</summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData("the map is lost")]
    [InlineData("the map was changed by hand")]
    [InlineData("a column got another month")]
    [InlineData("a column became text")]
    public async Task A_data_set_whose_places_changed_fails_and_does_not_show_a_neighbour(string what)
    {
        var (v, doc, _, expected, beside, dataset) = await PublishedYearAsync();
        var mine = $"SELECT * FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'";
        Same(expected, Assert.Single(await NamedAsync(mine)));
        Assert.Equal("Current", await StateAsync(dataset));

        await FrozenAsync(v, false);
        await ExecuteAsync(what switch
        {
            "the map is lost" => $"DELETE FROM rpt.ViewSlot WHERE ViewName = N'{beside}'",
            "the map was changed by hand" => $"UPDATE rpt.ViewSlot SET Slot = Slot + 5000 WHERE ViewName = N'{beside}' AND ColumnDefId = {v.Cols[YearCode(1, 1)]}",
            "a column became text" => $"UPDATE cfg.ColumnDef SET DataType = 0 WHERE Id = {v.Cols[YearCode(1, 1)]}",
            _ => $"UPDATE cfg.ColumnDef SET MonthNumber = 2 WHERE Id = {v.Cols[YearCode(1, 1)]}",
        });
        await FrozenAsync(v, true);

        // The views say themselves what they were made from; a map changed by hand is seen at the next real change.
        await AddMonthColumnsAsync(v, 6, 50, 1);
        await StableOnlyAsync(v);

        var refused = await Assert.ThrowsAsync<SqlException>(() => NamedAsync(mine));
        Assert.Contains(refused.Errors.Cast<SqlError>(), e => e.Number == 207);
        Assert.Equal("Stale", await StateAsync(dataset));

        await using (var db = _sql.CreateContext())
        {
            Assert.Equal("Altered", Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(null, default), r => r.ViewName == dataset).Action);
        }

        Assert.Equal("Current", await StateAsync(dataset));
        var again = Assert.Single(await NamedAsync(mine));
        if (what.StartsWith("a column", StringComparison.Ordinal))
        {
            expected.Remove(YearCode(1, 1));
        }

        Same(expected, again);
    }

    /// <summary>A year sheet wide enough for the view beside, its numbers and a data set over all of its columns.</summary>
    private async Task<(Version V, long Doc, List<WideColumn> Columns, Dictionary<string, object?> Expected, string Beside, string Dataset)> PublishedYearAsync()
    {
        var columns = Enumerable.Range(1, 41).SelectMany(g => Enumerable.Range(1, 12).Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        for (var month = 1; month <= 12; month++)
        {
            await SeedPeriodAsync(doc, v, methodology, 209900 + month, columns.Where(c => c.Month == month).ToList(), expected);
        }

        await GenerateAsync(v.VersionId, routing: false);
        var (_, dataset) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns);
        var beside = Sanitize($"v_{tpl}_S_T") + "_b";
        Assert.Contains($"[{beside}]", await DefinitionAsync(dataset), StringComparison.Ordinal);
        return (v, doc, columns, expected, beside, dataset);
    }

    /// <summary>
    /// The view of a version leaves the results of the owner months out (empty numbers) where its query would have too many tables. The number
    /// of columns must not bring it there: all are read together, so also a table of more than 250 has the results.
    /// </summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(230, 12, false)]
    [InlineData(243, 12, true)]
    [InlineData(0, 243, true)]
    [InlineData(300, 300, true)]
    public async Task A_version_view_has_the_results_of_the_owner_months_whatever_its_width(int entered, int calculated, bool condition)
    {
        var columns = Enumerable.Range(0, entered + calculated).Select(i => new WideColumn(
            YearCode((i / 12) + 1, (i % 12) + 1), i < entered ? CellDataType.Decimal : CellDataType.Calculated, (byte)((i % 12) + 1))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        await BindAsync(v, columns);
        if (condition)
        {
            await ExecuteAsync($"UPDATE cfg.CalculationBinding SET MatchJson = N'{{\"{v.Cols[columns[0].Code]}\":\"1\"}}' WHERE TableDefId = {v.TableId}");
        }

        await GenerateAsync(v.VersionId, routing: true);

        Assert.Contains(
            "LEFT HASH JOIN (SELECT k.ProjectId, k.DocumentId, k.Yr, k.SourceRowKey",
            await DefinitionAsync(Sanitize($"v_{tpl}_S_T") + "_v1"),
            StringComparison.Ordinal);

        // Without routing a row has its own month only: no owner results are asked for, so none can be left out.
        if (entered + calculated <= 242)   // with the service tables that is the limit of 250
        {
            await SetLayoutAsync(v.VersionId, 0);   // a year layout is routed always
            await GenerateAsync(v.VersionId, routing: false);
            var own = await DefinitionAsync(Sanitize($"v_{tpl}_S_T") + "_v1");
            Assert.Contains("CalculationResult", own, StringComparison.Ordinal);
            Assert.DoesNotContain("orv", own, StringComparison.Ordinal);
        }
    }

    /// <summary>Too little of it is numbers, and only they go in blocks: the generation names the table and the bytes, the preview says what to do, in our words.</summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    public async Task A_table_that_does_not_fit_even_so_is_named_and_the_preview_explains()
    {
        var columns = Codes("D", 800, CellDataType.Date).Concat(Codes("K", 20, CellDataType.Calculated)).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var methodology = await BindAsync(v, columns);
        await SeedPeriodAsync(doc, v, methodology, 209901, columns, columns.ToDictionary(c => c.Code, MixedValue, StringComparer.Ordinal));
        var status = new ReportViewStatus();
        await using (var db = _sql.CreateContext())
        {
            await new ReportViewGenerator(db, status).GenerateAsync(v.VersionId, default);
        }

        var remark = Assert.Single(status.TooWide());
        Assert.Contains($"template {tpl}, sheet S, table T", remark, StringComparison.Ordinal);
        Assert.EndsWith("bytes, the limit is 8060", remark, StringComparison.Ordinal);

        var (revision, _) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns);
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => PreviewRowsAsync(revision, doc));
        Assert.Equal("err.ECR-RDS-0422.rowTooWide", refused.Details!["messageKey"]);
        Assert.DoesNotContain("8060", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>The remark on the health card is the width and nothing else the generator said of the same view.</summary>
    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData("")]
    [InlineData("; type conflict across versions, exposed as nvarchar: A, B")]
    [InlineData("; 188 names of links, sheets or rows left out, the view has no room for them (1024 columns, a row of 8060 bytes): L1_Name_en, L1_Name_ru")]
    [InlineData("; type conflict across versions, exposed as nvarchar: A; 2 names of links, sheets or rows left out, the view has no room for them (1024 columns, a row of 8060 bytes): L1_Name_en")]
    public void The_remark_about_the_width_ends_before_what_else_was_said(string beside)
        => Assert.Equal(
            "template T, sheet S, table A: 9000 bytes, the limit is 8060",
            ReportViewGenerator.TooWide("row too wide: template T, sheet S, table A: 9000 bytes, the limit is 8060" + beside));

    /// <summary>
    /// F152: the server needed more than twenty seconds of processor time to plan the preview of 696 columns, and once more than the limit of
    /// thirty. Processor time is measured, not the clock: what else runs on the computer does not count. The rows are the first ones in order.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rds-wide-preview-plan")]
    public async Task A_preview_of_the_widest_year_sheet_is_planned_in_seconds()
    {
        const int LimitMs = 15_000;   // measured: 44,000 to 67,000 before, 4,400 to 8,200 after
        var columns = Enumerable.Range(1, 58).SelectMany(g => Enumerable.Range(1, 12)
            .Select(m => new WideColumn(YearCode(g, m), GroupType(g), (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var project = await ProjectOfAsync(doc);
        var methodology = await BindAsync(v, columns);
        var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        var january = columns.Where(c => c.Month == 1).ToList();
        await SeedPeriodAsync(doc, v, methodology, 209901, january, expected);
        long second;
        await using (var db = _sql.CreateContext())
        {
            var other = new Document(project, "WIDE2", 1, Now);
            db.Documents.Add(other);
            await db.SaveChangesAsync();
            second = other.Id;
        }

        await SeedPeriodAsync(second, v, methodology, 209901, january, expected);
        await GenerateAsync(v.VersionId, routing: false);
        var (revision, _) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns);

        await using (var connection = new SqlConnection(_sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            const string Used = "SELECT cpu_time FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            command.CommandText = Used;
            var before = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            command.CommandText = $"EXEC rpt.usp_PreviewDataset @RevisionId = {revision}, @ProjectId = {project}, @Top = 100";
            await command.ExecuteNonQueryAsync();
            command.CommandText = Used;
            var used = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) - before;
            Assert.True(used < LimitMs, $"the preview took {used} ms of processor time, the limit is {LimitMs}");
        }

        await using var context = _sql.CreateContext();
        var preview = await new ReportDatasetViewGenerator(context).PreviewAsync(revision, project, null, null, null, 3, default);
        var at = preview.Columns.ToList();
        Assert.Equal(
            [(doc, "R1"), (doc, "R2"), (second, "R1")],
            preview.Rows.Select(r => (Convert.ToInt64(r[at.IndexOf("_DocumentId")], CultureInfo.InvariantCulture), (string)r[at.IndexOf("_RowKey")]!)));
    }

    /// <summary>AC-P: the preview of a wide data set runs the same number of statements for one document and for two hundred.</summary>
    [Fact]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    public async Task A_wide_data_set_takes_as_many_statements_for_two_hundred_documents_as_for_one()
    {
        var columns = Enumerable.Range(1, 40).SelectMany(g => Enumerable.Range(1, 12).Select(m => new WideColumn(YearCode(g, m), CellDataType.Decimal, (byte)m))).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var first = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var expected = columns.ToDictionary(c => c.Code, c => (object?)YearNumber(c.Code), StringComparer.Ordinal);
        var january = columns.Where(c => c.Month == 1).ToList();
        await SeedPeriodAsync(first, v, null, 209901, january, expected);
        await GenerateAsync(v.VersionId, routing: false);
        var (revision, _) = await PublishColumnsAsync(tpl, ReportDatasetSourceShape.Wide, columns);
        var project = await ProjectOfAsync(first);
        var one = await StatementsAsync($"EXEC rpt.usp_PreviewDataset @RevisionId = {revision}, @ProjectId = {project}, @Top = 1000");

        List<long> others;
        await using (var db = _sql.CreateContext())
        {
            var more = Enumerable.Range(2, 199).Select(i => new Document(project, "WIDE" + i.ToString(CultureInfo.InvariantCulture), 1, Now)).ToList();
            db.Documents.AddRange(more);
            await db.SaveChangesAsync();
            others = [.. more.Select(d => d.Id)];
        }

        foreach (var id in others)
        {
            await SeedPeriodAsync(id, v, null, 209901, january, expected);
        }

        var many = await StatementsAsync($"EXEC rpt.usp_PreviewDataset @RevisionId = {revision}, @ProjectId = {project}, @Top = 1000");

        Assert.Equal((2, 400), (one.Rows, many.Rows));   // rows R1 and R2 of each document
        Assert.True(one.Statements > 0);
        Assert.Equal(one.Statements, many.Statements);
    }

    /// <summary>
    /// The names of links and units: every join more in a wide view costs the server a second of planning, so the number of joins must not follow
    /// the number of link columns or of languages. Counted in the plan, not measured by the clock.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-names-plan")]
    public async Task The_plan_of_a_view_does_not_grow_with_its_links_and_units()
    {
        var languages = Convert.ToInt32((await QueryAsync("SELECT COUNT(*) FROM sys_ecr.Language WHERE IsActive = 1"))[0][0], CultureInfo.InvariantCulture);
        Assert.True(languages > 1, $"{languages} languages");
        var found = new Dictionary<string, List<(int Lookups, int Joins)>>(StringComparer.Ordinal);
        foreach (var links in new[] { 2, 6 })
        {
            var columns = Codes("L", links, CellDataType.Lookup).Concat(Codes("U", links, CellDataType.Unit)).Concat(Codes("E", 24, CellDataType.Decimal)).ToList();
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
            await SetLayoutAsync(v.VersionId, 1);
            await GenerateAsync(v.VersionId, routing: false);
            foreach (var suffix in new[] { "", "_v1", "_m" })
            {
                var view = Sanitize($"v_{tpl}_S_T") + suffix;
                Assert.Equal(
                    links * 2 * languages,
                    (int)(await QueryAsync($"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]') AND name LIKE N'[LU]00_[_]Name[_]%'"))[0][0]!);

                if (suffix != "_m")
                {
                    // Both halves of the view look a name up by its key, also where the server expects few records: one lookup for links, one for units.
                    var text = await DefinitionAsync(view);
                    var archive = text.IndexOf("arc.TableInstance", StringComparison.Ordinal);
                    Assert.True(archive > 0, $"{view}: no archive half");
                    Assert.Equal(2, Regex.Count(text[..archive], @"\bnm WITH \(FORCESEEK\)"));
                    Assert.Equal(2, Regex.Count(text[archive..], @"\bnm WITH \(FORCESEEK\)"));
                }

                // The view of months carries the names through its list of months: a report that asks for none must not look them up there either.
                Assert.DoesNotMatch(NameLookup, await PlanAsync($"SELECT _RowKey, E001 FROM rpt.[{view}]"));
                var plan = await PlanAsync($"SELECT * FROM rpt.[{view}]");
                var lookups = Regex.Count(plan, NameLookup);
                var joins = Regex.Count(plan, "<RelOp [^>]*LogicalOp=\"[^\"]*(Join|Apply)\"");
                Assert.True(joins > 0, "no join in the plan");
                if (!found.TryGetValue(suffix, out var list))
                {
                    found[suffix] = list = [];
                }

                list.Add((lookups, joins));
            }
        }

        Assert.All(found, f =>
        {
            Assert.Equal(4, f.Value[0].Lookups);   // records and units, months in work and archived ones
            Assert.Equal(f.Value[0], f.Value[1]);
        });
    }

    /// <summary>
    /// Every link and unit has its own name in every language: two of one record, one that is empty, a deleted record, records without a name of
    /// their own. So in a month in work, in an archived one, in a copy of the sheet and in another version of the same view.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-names-plan")]
    public async Task Each_link_and_unit_of_a_row_has_its_own_name()
    {
        const int Work = 209901, Archived = 209902;
        var columns = Codes("L", 6, CellDataType.Lookup).Concat(Codes("U", 3, CellDataType.Unit)).Concat(Codes("E", 2, CellDataType.Decimal)).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var first = await AddColumnsVersionAsync(templateId, TableLayoutKind.PerPeriodInstance, columns);
        var second = await AddColumnsVersionAsync(templateId, TableLayoutKind.PerPeriodInstance, columns, number: "2");
        var doc = await NewDocumentAsync(first.VersionId, PeriodKind.Monthly);
        var other = await NewDocumentAsync(second.VersionId, PeriodKind.Monthly);
        await NamedCellsAsync(first, doc, Work, null);
        await NamedCellsAsync(first, doc, Archived, null);
        await NamedCellsAsync(second, other, Work, null);
        var copy = Convert.ToInt64((await QueryAsync($"""
            DECLARE @sheet int = (SELECT SheetDefId FROM cfg.TableDef WHERE Id = {first.TableId}), @own bigint;
            INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId) VALUES ({doc}, @sheet);
            SET @own = SCOPE_IDENTITY();
            INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, CopyOfId, CopyOrdinal) VALUES ({doc}, @sheet, @own, 2);
            SELECT CAST(SCOPE_IDENTITY() AS bigint);
            """))[0][0], CultureInfo.InvariantCulture);
        await NamedCellsAsync(first, doc, Work, copy);
        await ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId FROM doc.TableInstance WHERE PeriodKey = {Archived} AND DocumentId = {doc};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.ModifiedAt
              FROM doc.TableRow AS r JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.PeriodKey = {Archived} AND i.DocumentId = {doc};
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
              FROM doc.CellValue AS c JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.PeriodKey = {Archived} AND i.DocumentId = {doc};
            DELETE c FROM doc.CellValue AS c JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId WHERE c.PeriodKey = {Archived} AND c.TableDefId = {first.TableId};
            DELETE r FROM doc.TableRow AS r JOIN arc.TableRow AS a ON a.PeriodKey = r.PeriodKey AND a.Id = r.Id WHERE r.PeriodKey = {Archived};
            DELETE i FROM doc.TableInstance AS i JOIN arc.TableInstance AS a ON a.PeriodKey = i.PeriodKey AND a.Id = i.Id WHERE i.PeriodKey = {Archived} AND i.DocumentId = {doc};
            """);
        await GenerateAsync(first.VersionId, routing: false);
        await GenerateAsync(second.VersionId, routing: false);

        var units = await QueryAsync("SELECT COALESCE(NULLIF(JSON_VALUE(u.NameL10n, N'$.\"en\"'), N''), u.Code) FROM uom.Unit AS u WHERE u.Id IN (SELECT MIN(Id) FROM uom.Unit UNION ALL SELECT MAX(Id) FROM uom.Unit) ORDER BY u.Id");
        string[] mine = [$"{doc}/{Work}/1/False", $"{doc}/{Work}/2/False", $"{doc}/{Archived}/1/True"];
        foreach (var (suffix, places) in new (string Suffix, string[] Places)[] { ("", [.. mine, $"{other}/{Work}/1/False"]), ("_v1", mine), ("_v2", [$"{other}/{Work}/1/False"]) })
        {
            var view = Sanitize($"v_{tpl}_S_T") + suffix;
            var rows = await NamedAsync($"SELECT * FROM rpt.[{view}]");
            string Place(Dictionary<string, object?> r)
                => string.Create(CultureInfo.InvariantCulture, $"{r["_DocumentId"]}/{r["_PeriodKey"]}/{r["_SheetCopyOrdinal"]}/{Convert.ToBoolean(r["_IsArchived"], CultureInfo.InvariantCulture)}");
            Assert.Equal(places.SelectMany(p => new[] { p + " R1", p + " R2" }).Order(StringComparer.Ordinal), rows.Select(r => Place(r) + " " + r["_RowKey"]).Order(StringComparer.Ordinal));
            object?[] Names(Dictionary<string, object?> r, string language) => [.. columns.Where(c => c.Code[0] == 'L').Select(c => r[$"{c.Code}_Name_{language}"])];
            Assert.All(rows.Where(r => (string)r["_RowKey"]! == "R1"), r =>
            {
                Assert.Equal(new object?[] { "A en", "B en", "C", null, "A en", "D" }, Names(r, "en"));
                Assert.Equal(new object?[] { "A ru", "B en", "C ru", null, "A ru", "D" }, Names(r, "ru"));
                Assert.Equal(new[] { units[0][0], null, units[1][0] }, new[] { r["U001_Name_en"], r["U002_Name_en"], r["U003_Name_en"] });
            });
            Assert.All(rows.Where(r => (string)r["_RowKey"]! == "R2"), r => Assert.Equal(new object?[] { "B en", null, null, null, null, "A en" }, Names(r, "en")));
            Assert.Equal(
                [("nvarchar", (short)8000, true)],
                (await QueryAsync($"SELECT DISTINCT TYPE_NAME(user_type_id), max_length, is_nullable FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]') AND name LIKE N'[LU]00_[_]Name[_]%'"))
                    .Select(r => ((string)r[0]!, (short)r[1]!, (bool)r[2]!)));
        }
    }

    /// <summary>
    /// A report tool sorts, groups, joins and copies whole rows, and the server keeps rows of 8,060 bytes at most for that (error 511). The names go
    /// into a view only while a filled row fits: long names, filled texts and all numbers. What finds no room is told, and no number is lost.
    /// </summary>
    [Theory]
    [Trait("Requirement", "rpt-names-row-size")]
    [InlineData(275, "all")]
    [InlineData(330, "some")]
    [InlineData(400, "none")]
    public async Task A_filled_row_with_names_can_be_sorted_grouped_joined_and_copied(int numbers, string named)
    {
        const int Period = 209901, Links = 3;
        var languages = (await QueryAsync("SELECT Code FROM sys_ecr.Language WHERE IsActive = 1 ORDER BY Ordinal")).Select(r => (string)r[0]!).ToList();
        var columns = Codes("E", numbers, CellDataType.Formula).Concat(Codes("S", 2, CellDataType.String)).Concat(Codes("L", Links, CellDataType.Lookup)).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        var values = columns.ToDictionary(c => c.Code, c => c.Type switch { CellDataType.Formula => Number(7, 2), CellDataType.String => new string('t', 35), _ => (object?)null }, StringComparer.Ordinal);
        await SeedPeriodAsync(doc, v, null, Period, columns, values);
        await FillNamesAsync(v, doc, Period, languages);
        await GenerateAsync(v.VersionId, routing: false);
        var said = string.Join('\n', (await QueryAsync($"EXEC rpt.usp_GenerateStableViews @TemplateVersionId = {v.VersionId}, @MonthRouting = 0")).Select(r => string.Join('|', r)));

        var stable = Sanitize($"v_{tpl}_S_T");
        foreach (var view in new[] { stable, stable + "_v1" })
        {
            var all = (await QueryAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]') ORDER BY column_id")).Select(r => (string)r[0]!).ToList();
            var names = all.Where(c => c.Contains("_Name_", StringComparison.Ordinal) || c.StartsWith("_SheetName_", StringComparison.Ordinal)).ToList();
            Assert.Equal(numbers, all.Count(c => c.Length == 4 && c[0] == 'E'));
            Assert.Contains("_AddedAfterApproval", all);   // F13: the mark of a late row is no name, it stays also where no name fits

            var list = string.Join(", ", all.Select(c => $"[{c}]"));
            foreach (var query in new[]
                     {
                         $"SELECT * FROM rpt.[{view}] ORDER BY _RowOrdinal DESC, _RowKey",
                         $"SELECT DISTINCT * FROM rpt.[{view}]",
                         $"SELECT {list} FROM rpt.[{view}] GROUP BY {list}",
                         $"SELECT a.* FROM rpt.[{view}] AS a INNER HASH JOIN (SELECT DISTINCT RowKey FROM doc.TableRow) AS k ON k.RowKey = a._RowKey",
                         $"SELECT * INTO #copy FROM rpt.[{view}]; SELECT * FROM #copy",
                     })
            {
                var row = Assert.Single(await NamedAsync(query), r => (string)r["_RowKey"]! == "R1");
                Same(values.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal), row);
                Assert.All(names, n => Assert.Equal(new string('n', 72) + n[(n.LastIndexOf('_') + 1)..], row[n]));
            }

            Assert.InRange(await FilledRowBytesAsync(view), 1, 8060);
            Assert.All(names.GroupBy(n => n[..n.LastIndexOf('_')], StringComparer.Ordinal), g => Assert.Equal(languages.Count, g.Count()));   // in all languages or in none
            var most = (Links + 1) * languages.Count;
            Assert.True(named switch { "all" => names.Count == most, "none" => names.Count == 0, _ => names.Count > 0 && names.Count < most }, $"{view}: {names.Count} names of {most}, expected {named}");
        }

        Assert.Equal(named != "all", said.Contains("a row of 8060 bytes", StringComparison.Ordinal) && said.Contains($"L{Links:000}_Name_{languages[0]}", StringComparison.Ordinal));
    }

    /// <summary>
    /// The view with a row for each month gives month columns of any other code twice: as they are and once more under the name of their value. An
    /// empty number is as long as a full one, so the names of links leave room for these too.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-names-row-size")]
    public async Task A_filled_row_of_the_view_of_months_can_be_sorted_when_its_values_have_columns_of_their_own()
    {
        const int Period = 209901, Values = 32;
        var languages = (await QueryAsync("SELECT Code FROM sys_ecr.Language WHERE IsActive = 1 ORDER BY Ordinal")).Select(r => (string)r[0]!).ToList();
        var numbers = Enumerable.Range(0, Values * 12).Select(i => new WideColumn(string.Create(CultureInfo.InvariantCulture, $"E{i + 1:000}"), CellDataType.Decimal, (byte)((i % 12) + 1))).ToList();
        var columns = numbers.Concat(Codes("L", 3, CellDataType.Lookup)).ToList();
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, columns);
        await SetLayoutAsync(v.VersionId, 1);
        await ExecuteAsync($"""
            INSERT INTO cfg.MonthInputAlias (TableDefId, ColumnDefId, MonthNumber, Alias)
            SELECT TableDefId, Id, MonthNumber, CONCAT(N'VAL', (Ordinal - 1) / 12) FROM cfg.ColumnDef WHERE TableDefId = {v.TableId} AND IsMonthColumn = 1;
            """);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        await SeedPeriodAsync(doc, v, null, Period, columns, columns.ToDictionary(c => c.Code, c => c.Type == CellDataType.Decimal ? Number(7, 2) : (object?)null, StringComparer.Ordinal));
        await FillNamesAsync(v, doc, Period, languages);
        await GenerateAsync(v.VersionId, routing: false);

        var months = Sanitize($"v_{tpl}_S_T") + "_mm";
        Assert.True(await ExistsAsync(months));
        Assert.InRange(await FilledRowBytesAsync(months), 1, 8060);
        var rows = (await NamedAsync($"SELECT * FROM rpt.[{months}] ORDER BY _RowKey, _Month")).Where(r => (string)r["_RowKey"]! == "R1").ToList();

        Assert.Contains(rows, r => Convert.ToInt32(r["_Month"], CultureInfo.InvariantCulture) == 0);
        Assert.Contains(rows, r => Equals(r["VAL31"], Number(7, 2)));
        Assert.Equal(rows.Count, (await NamedAsync($"SELECT DISTINCT * FROM rpt.[{months}]")).Count(r => (string)r["_RowKey"]! == "R1"));
    }

    /// <summary>A report reads a name by its column: a view that has a name keeps it when a newer version of the table is too wide for names.</summary>
    [Fact]
    [Trait("Requirement", "rpt-names-row-size")]
    public async Task A_name_a_view_has_stays_when_the_table_gets_wider()
    {
        var links = Codes("L", 2, CellDataType.Lookup);
        var (templateId, tpl) = await NewTemplateAsync();
        var narrow = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, [.. links, .. Codes("E", 5, CellDataType.Decimal)]);
        await SetLayoutAsync(narrow.VersionId, 1);
        await GenerateAsync(narrow.VersionId, routing: false);
        var stable = Sanitize($"v_{tpl}_S_T");
        Task<List<object?[]>> NamesAsync(string view)
            => QueryAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]') AND (name LIKE N'%[_]Name[_]%' OR name LIKE N'[_]SheetName[_]%') ORDER BY name");
        var before = await NamesAsync(stable);
        Assert.NotEmpty(before);

        var wide = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, [.. links, .. Codes("E", 430, CellDataType.Decimal)], number: "2");
        await SetLayoutAsync(wide.VersionId, 1);
        await GenerateAsync(wide.VersionId, routing: false);

        Assert.Equal(before.Select(r => r[0]), (await NamesAsync(stable)).Select(r => r[0]));
        Assert.True(await ExistsAsync(stable + "_v2"));
        Assert.Empty(await NamesAsync(stable + "_v2"));
    }

    /// <summary>
    /// F13: a view made before the mark of a late row, whose names take every place that is left. The mark gets its place first, a name gives way:
    /// without the mark a report can't get the sum of the page.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F13")]
    public async Task The_mark_of_a_late_row_takes_a_place_before_the_names_a_view_has()
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddColumnsVersionAsync(templateId, TableLayoutKind.MonthsInColumns, Codes("E", 3, CellDataType.Decimal));
        await SetLayoutAsync(v.VersionId, 0);
        await GenerateAsync(v.VersionId, routing: false);
        var view = Sanitize($"v_{tpl}_S_T");
        var had = (await QueryAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]') ORDER BY column_id")).Select(r => (string)r[0]!).ToList();
        var names = had.Where(c => c.StartsWith("_SheetName_", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(names);
        Assert.DoesNotContain("_AddedAfterApproval", had);
        await SetLayoutAsync(v.VersionId, 1);

        async Task<(string Sql, string? LeftOut)> ColumnsAsync(int room)
        {
            var row = Assert.Single(await QueryAsync($"SELECT Sql, LeftOut FROM rpt.fn_NameColumnsSql(N'{v.TableId}', N'{view}', {room}, 8060, N'[]', N'')"));
            return ((string)row[0]!, (string?)row[1]);
        }

        var enough = await ColumnsAsync(names.Count + 1);
        Assert.Contains("[_AddedAfterApproval]", enough.Sql, StringComparison.Ordinal);
        Assert.All(names, n => Assert.Contains($"[{n}]", enough.Sql, StringComparison.Ordinal));
        Assert.Null(enough.LeftOut);

        var full = await ColumnsAsync(names.Count);
        Assert.Contains("[_AddedAfterApproval]", full.Sql, StringComparison.Ordinal);
        Assert.Contains("_SheetName_", full.LeftOut, StringComparison.Ordinal);
        Assert.DoesNotContain("_AddedAfterApproval", full.LeftOut, StringComparison.Ordinal);
    }

    /// <summary>
    /// Bytes of a row that carries every number and names of 74 letters. The server may carry the numbers packed and sort a longer row, and with the
    /// next plan refuse it, so the length is checked beside the reads.
    /// </summary>
    private async Task<int> FilledRowBytesAsync(string view) => (int)(await QueryAsync($"""
        SELECT 4 + (COUNT(*) + 7) / 8 + SUM(CASE WHEN TYPE_NAME(system_type_id) NOT LIKE N'%char' THEN CAST(max_length AS int)
                                                 WHEN name LIKE N'%[_]Name[_]%' OR name LIKE N'[_]SheetName[_]%' THEN 2 + 2 * 74 ELSE 2 END)
          FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]')
        """))[0][0]!;

    /// <summary>Names of 74 letters in every language for the sheet and for a record that every link of row R1 points at.</summary>
    private async Task FillNamesAsync(Version v, long doc, int period, List<string> languages)
    {
        var longNames = JsonSerializer.Serialize(languages.ToDictionary(l => l, l => new string('n', 72) + l, StringComparer.Ordinal));
        await ExecuteAsync($$"""
            DECLARE @reg int = (SELECT MAX(LookupRegistryDefId) FROM cfg.ColumnDef WHERE TableDefId = {{v.TableId}}), @entry bigint;
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@reg, N'A', N'{{longNames}}', '2099-01-01', 1);
            SET @entry = SCOPE_IDENTITY();
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
            SELECT {{period}}, r.Id, cd.Id, {{v.TableId}}, @entry
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN cfg.ColumnDef AS cd ON cd.TableDefId = i.TableDefId AND cd.LookupRegistryDefId IS NOT NULL
             WHERE i.DocumentId = {{doc}} AND i.TableDefId = {{v.TableId}} AND r.RowKey = N'R1';
            INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, NameOverrideL10n) SELECT {{doc}}, SheetDefId, N'{{longNames}}' FROM cfg.TableDef WHERE Id = {{v.TableId}};
            """);
    }

    /// <summary>Two rows with links and units; the records are those of the registry of the version, made once. B is deleted after it was chosen.</summary>
    private async Task NamedCellsAsync(Version v, long documentId, int period, long? sheetCopyId)
    {
        var (_, r1, r2) = await InstanceAsync(documentId, period, v.TableId, sheetCopyId);
        await ExecuteAsync($$"""
            DECLARE @reg int = (SELECT MAX(LookupRegistryDefId) FROM cfg.ColumnDef WHERE TableDefId = {{v.TableId}});
            IF NOT EXISTS (SELECT 1 FROM dic.RegistryEntry WHERE RegistryDefId = @reg)
                INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId)
                VALUES (@reg, N'A', N'{"en":"A en","ru":"A ru","kz":"A kz"}', '2099-01-01', 1), (@reg, N'B', N'{"en":"B en"}', '2099-01-01', 1),
                       (@reg, N'C', N'{"ru":"C ru","en":""}', '2099-01-01', 1), (@reg, N'D', N'no json', '2099-01-01', 1);
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
            SELECT {{period}}, x.RowId, cd.Id, {{v.TableId}}, e.Id
              FROM (VALUES ({{r1}}, N'L001', N'A'), ({{r1}}, N'L002', N'B'), ({{r1}}, N'L003', N'C'), ({{r1}}, N'L005', N'A'), ({{r1}}, N'L006', N'D'),
                           ({{r2}}, N'L001', N'B'), ({{r2}}, N'L006', N'A')) AS x (RowId, Col, Entry)
              JOIN cfg.ColumnDef AS cd ON cd.TableDefId = {{v.TableId}} AND cd.Code = x.Col
              JOIN dic.RegistryEntry AS e ON e.RegistryDefId = @reg AND e.Code = x.Entry;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueUnitId)
            SELECT {{period}}, {{r1}}, cd.Id, {{v.TableId}}, CASE cd.Code WHEN N'U001' THEN (SELECT MIN(Id) FROM uom.Unit) ELSE (SELECT MAX(Id) FROM uom.Unit) END
              FROM cfg.ColumnDef AS cd WHERE cd.TableDefId = {{v.TableId}} AND cd.Code IN (N'U001', N'U003');
            UPDATE dic.RegistryEntry SET IsDeleted = 1, IsActive = 0, DeletedAt = '2099-02-01', DeletedByUserId = 1 WHERE RegistryDefId = @reg AND Code = N'B';
            """);
    }

    private const string NameLookup = "<Object [^>]*Table=\"\\[(RegistryEntry|Unit)\\]\"";

    /// <summary>The estimated plan of a query, as XML; nothing is run.</summary>
    private async Task<string> PlanAsync(string query)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = "SET SHOWPLAN_XML ON";
        await command.ExecuteNonQueryAsync();
        command.CommandText = query;
        var plan = (string)(await command.ExecuteScalarAsync())!;
        command.CommandText = "SET SHOWPLAN_XML OFF";
        await command.ExecuteNonQueryAsync();
        return plan;
    }

    private static string YearCode(int group, int month) => string.Create(CultureInfo.InvariantCulture, $"G{group:00}_M{month:00}");

    private static CellDataType GroupType(int group)
        => (group % 3) switch { 1 => CellDataType.Decimal, 2 => CellDataType.Formula, _ => CellDataType.Calculated };

    /// <summary>Zero, negative, the longest fraction and an empty cell are all among them.</summary>
    private static decimal? YearNumber(string code)
    {
        var group = int.Parse(code[1..3], CultureInfo.InvariantCulture);
        var month = int.Parse(code[5..], CultureInfo.InvariantCulture);
        return group % 7 == 4 ? null : Number(group * 100 + month, group % 5);
    }

    private static decimal Number(int own, int kind)
        => kind switch { 0 => 0m, 1 => -own - 0.1234567890123456m, 2 => 123456789012.1234567890123456m, _ => own };

    private static List<WideColumn> Codes(string prefix, int count, CellDataType type)
        => [.. Enumerable.Range(1, count).Select(i => new WideColumn(string.Create(CultureInfo.InvariantCulture, $"{prefix}{i:000}"), type))];

    private static object? MixedValue(WideColumn column)
    {
        var i = int.Parse(column.Code[1..], CultureInfo.InvariantCulture);
        return i % 7 == 4 ? null : column.Type switch
        {
            CellDataType.String => $"text {i}",
            CellDataType.Date => new DateTime(2099, 1, 1).AddDays(i),
            CellDataType.Bool => i % 2 == 0,
            _ => Number(i, i % 5),
        };
    }

    private static void Same(Dictionary<string, object?> expected, Dictionary<string, object?> row)
    {
        var wrong = expected.Where(e => !Equals(e.Value, row[e.Key])).Select(e => $"{e.Key}: {e.Value ?? "-"} <> {row[e.Key] ?? "-"}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {expected.Count}: {string.Join("; ", wrong.Take(10))}");
    }

    private async Task<Version> AddColumnsVersionAsync(int templateId, TableLayoutKind kind, List<WideColumn> wanted, string number = "1")
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, kind, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var registry = 0;
        if (wanted.Any(c => c.Type == CellDataType.Lookup))
        {
            registry = (int)(await QueryAsync($"INSERT INTO cfg.RegistryDef (Code, NameL10n) OUTPUT inserted.Id VALUES (N'WIDE{version.Id}', N'{{}}')"))[0][0]!;
        }

        var columns = wanted.Select((c, i) =>
        {
            var column = new ColumnDef(table.Id, EcrCode.Create(c.Code), Name(c.Code), i + 1, c.Type);
            if (c.Type == CellDataType.Lookup)
            {
                column.SetLookup(registry);
            }

            if (c.Month is { } month)
            {
                column.SetMonth(true, month);
            }

            return column;
        }).ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal));
    }

    /// <summary>A methodology with an output <c>O_code</c> for every calculated column.</summary>
    private async Task<int> BindAsync(Version v, List<WideColumn> columns)
    {
        await using var db = _sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create("WID" + Guid.NewGuid().ToString("N")[..8]), Name("wide"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(columns.Where(c => c.Type == CellDataType.Calculated)
            .Select(c => new CalculationBinding(v.TableId, v.Cols[c.Code], methodology.Id, "O_" + c.Code, "{}")));
        await db.SaveChangesAsync();
        return version.Id;
    }

    /// <summary>The instance of the period and its cells in R1; a calculated number goes into a current run, a calculated text into the cell.</summary>
    private async Task SeedPeriodAsync(
        long documentId, Version v, int? methodologyVersion, int period, List<WideColumn> columns, Dictionary<string, object?> values)
    {
        var (instance, row, _) = await InstanceAsync(documentId, period, v.TableId);
        var cells = JsonSerializer.Serialize(columns.Where(c => values[c.Code] is not null).Select(c => new
        {
            id = v.Cols[c.Code],
            code = c.Code,
            calc = c.Type is CellDataType.Calculated or CellDataType.Formula ? 1 : 0,
            result = c.Type == CellDataType.Calculated && values[c.Code] is decimal ? 1 : 0,
            n = values[c.Code] is decimal n ? n.ToString(CultureInfo.InvariantCulture) : null,
            s = values[c.Code] as string,
            d = values[c.Code] is DateTime d ? d.ToString("s", CultureInfo.InvariantCulture) : null,
            b = values[c.Code] is bool b ? (b ? "1" : "0") : null,
        }));
        const string Shape = "WITH (id int, code nvarchar(64), calc bit, result bit, n decimal(34, 16), s nvarchar(100), d datetime2(3), b bit)";
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, ValueDate, ValueBool, IsCalculated)
            SELECT {period}, {row}, j.id, {v.TableId}, j.n, j.s, j.d, j.b, j.calc FROM OPENJSON(N'{cells}') {Shape} AS j WHERE j.result = 0;
            """);
        if (methodologyVersion is null)
        {
            return;
        }

        await using var db = _sql.CreateContext();
        var run = new CalculationRun(await ProjectOfAsync(documentId), period, triggeredByUserId: 1, Now, documentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete("Completed", Now, profileJson: null, errorMessage: null);
        run.MakeCurrent();
        await db.SaveChangesAsync();
        var unitId = await db.Units.Select(u => u.Id).FirstAsync();
        await ExecuteAsync($"""
            INSERT INTO calc.CalculationResult
                (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT {period}, NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {methodologyVersion}, {documentId}, {instance}, N'R1', N'O_' + j.code, j.n, {unitId}, 0
              FROM OPENJSON(N'{cells}') {Shape} AS j WHERE j.result = 1;
            """);
    }

    private async Task<(int Revision, string View)> PublishColumnsAsync(string template, ReportDatasetSourceShape shape, List<WideColumn> columns)
    {
        var code = "Wide" + Guid.NewGuid().ToString("N")[..10];
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null,
            [.. columns.Select(c => new DatasetColumnSpec(c.Code, c.Type == CellDataType.Date ? ReportDatasetColumnKind.Date : ReportDatasetColumnKind.Number))],
            [
                new DatasetSourceSpec(
                    null, template, "S", "T", shape, null, null, null, null, null,
                    columns.ToDictionary(c => c.Code, c => new DatasetMapSpec(ReportDatasetMapKind.Column, Column: c.Code)), null),
            ]);
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = await store.GetDraftAsync(id, default);
        Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
        var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        return (draft.RevisionId, result.ViewName);
    }

    private async Task<List<Dictionary<string, object?>>> PreviewRowsAsync(int revision, long document)
    {
        await using var db = _sql.CreateContext();
        var preview = await new ReportDatasetViewGenerator(db).PreviewAsync(revision, await ProjectOfAsync(document), null, null, null, 100, default);
        return [.. preview.Rows.Select(r => preview.Columns.Select((name, i) => (name, r[i])).ToDictionary(x => x.name, x => x.Item2, StringComparer.Ordinal))];
    }

    private async Task<int> ProjectOfAsync(long document)
    {
        await using var db = _sql.CreateContext();
        return await db.Documents.Where(d => d.Id == document).Select(d => d.ProjectId).FirstAsync();
    }

    private async Task<bool> ExistsAsync(string view)
        => (await QueryAsync($"SELECT 1 WHERE OBJECT_ID(N'rpt.[{view}]', N'V') IS NOT NULL")).Count == 1;

    private async Task<DateTime> ModifiedAsync(string view)
        => (DateTime)(await QueryAsync($"SELECT modify_date FROM sys.objects WHERE object_id = OBJECT_ID(N'rpt.[{view}]')"))[0][0]!;

    private async Task<int> SlotsAsync(string view, int? gone = null)
        => (int)(await QueryAsync($"SELECT COUNT(*) FROM rpt.ViewSlot WHERE ViewName = N'{view}'" + (gone is null ? "" : $" AND Scope = {gone}")))[0][0]!;

    private Task StableOnlyAsync(Version v, int routing = 0)
        => ExecuteAsync($"EXEC rpt.usp_GenerateStableViews @TemplateVersionId = {v.VersionId}, @MonthRouting = {routing}");

    private async Task<string> StateAsync(string dataset)
    {
        await using var db = _sql.CreateContext();
        return Assert.Single(await new ReportDatasetViewGenerator(db).ViewStatesAsync(default), s => s.ViewName == dataset).State;
    }

    /// <summary>Decimal columns of one month more, each with a number of its own in R1.</summary>
    private async Task AddMonthColumnsAsync(Version v, int month, int first, int count)
    {
        await FrozenAsync(v, false);
        await using var db = _sql.CreateContext();
        for (var g = first; g < first + count; g++)
        {
            var column = new ColumnDef(v.TableId, EcrCode.Create(YearCode(g, month)), Name("more"), 1000 + g, CellDataType.Decimal);
            column.SetMonth(true, (byte)month);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            v.Cols[YearCode(g, month)] = column.Id;
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                SELECT r.PeriodKey, r.Id, {column.Id}, {v.TableId}, {-1000 - g}, 0
                  FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.TableDefId = {v.TableId} AND i.PeriodKey = {209900 + month} AND r.RowKey = N'R1';
                """);
        }

        await FrozenAsync(v, true);
    }

    /// <summary>Triggers refuse another structure of a published version; the application clones it. For the places in a view both are the same.</summary>
    private Task FrozenAsync(Version v, bool frozen) => ExecuteAsync($"UPDATE cfg.TemplateVersion SET Status = {(frozen ? 1 : 0)} WHERE Id = {v.VersionId}");

    private async Task RetireAsync(Version v, bool retired, string columns)
    {
        await FrozenAsync(v, false);
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET IsDeleted = {(retired ? 1 : 0)} WHERE {columns}");
        await FrozenAsync(v, true);
    }

    private async Task<List<Dictionary<string, object?>>> NamedAsync(string query)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = query;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(Enumerable.Range(0, reader.FieldCount)
                .ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i), StringComparer.Ordinal));
        }

        return rows;
    }

    /// <summary>Statements executed (each returns its plan) and rows of the widest answer among them.</summary>
    private async Task<(int Statements, int Rows)> StatementsAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = "SET STATISTICS XML ON; " + text + "; SET STATISTICS XML OFF;";
        var statements = 0;
        var answer = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            var plan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase);
            statements += plan ? 1 : 0;
            var rows = 0;
            while (await reader.ReadAsync())
            {
                rows++;
            }

            answer = plan ? answer : Math.Max(answer, rows);
        }
        while (await reader.NextResultAsync());

        return (statements, answer);
    }

    private static string Sanitize(string name) => Regex.Replace(name, "[^A-Za-z0-9_]", "_");

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<(int TemplateId, string Code)> NewTemplateAsync()
    {
        await using var db = _sql.CreateContext();
        var code = "LFY" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var t = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(t);
        await db.SaveChangesAsync();
        return (t.Id, code);
    }

    private async Task<long> NewDocumentAsync(int versionId, PeriodKind kind)
    {
        await using var db = _sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Project(
            EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2099, 1, 1), new DateOnly(2099, 12, 31),
            versionId, kind, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        var count = kind == PeriodKind.Monthly ? 12 : 4;
        for (var s = 1; s <= count; s++)
        {
            var key = new PeriodKey(209900 + s);
            var firstMonth = kind == PeriodKind.Monthly ? s : 1 + ((s - 1) * 3);
            var lastMonth = kind == PeriodKind.Monthly ? s : firstMonth + 2;
            db.Periods.Add(new Period(project.Id, key, (byte)s, new DateOnly(2099, firstMonth, 1),
                new DateOnly(2099, lastMonth, DateTime.DaysInMonth(2099, lastMonth))));
        }

        var document = new Document(project.Id, "DOC" + tag, 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task<(long Instance, long R1, long R2)> InstanceAsync(long documentId, int periodKey, int tableId, long? sheetCopyId = null)
    {
        var loader = new BulkCellLoader(_sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None);
        var key = new PeriodKey(periodKey);
        await using var db = _sql.CreateContext();
        db.TableInstances.Add(new TableInstance(key, instanceId, documentId, tableId, Now, sheetCopyId));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create("R1"), 1, Now));
        db.TableRows.Add(new TableRow(key, rowId + 1, instanceId, RowKey.Create("R2"), 2, Now));
        await db.SaveChangesAsync();
        return (instanceId, rowId, rowId + 1);
    }

    private Task SetLayoutAsync(int versionId, int layout)
        => ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = {layout} WHERE Id = {versionId}");

    private async Task<string> DefinitionAsync(string view)
        => (string?)(await QueryAsync($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.[{view}]', N'V'))"))[0][0] ?? string.Empty;

    private async Task<List<object?[]>> QueryAsync(string text)
    {
        var list = new List<object?[]>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var values = new object?[reader.FieldCount];
            reader.GetValues(values!);
            list.Add([.. values.Select(v => v is DBNull ? null : v)]);
        }

        return list;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task GenerateAsync(int versionId, bool routing)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var proc in new[] { "rpt.usp_GenerateTemplateViews", "rpt.usp_GenerateStableViews" })
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = $"EXEC {proc} @TemplateVersionId = @v, @MonthRouting = @m";
            command.Parameters.AddWithValue("@v", versionId);
            command.Parameters.AddWithValue("@m", routing);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                // результат процедури не потрібен
            }
        }
    }
}
