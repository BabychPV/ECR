using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-shared-value-once: a year sheet has an instance in every month, and the wide view repeats its rows in each of them. A report that
/// adds up a data set must count a value as often as it was entered: once.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [InlineData(ReportDatasetSourceShape.Wide, "N_M09", TableLayoutKind.MonthsInColumns)]
    [InlineData(ReportDatasetSourceShape.MonthRows, "N", TableLayoutKind.MonthsInColumns)]
    [InlineData(ReportDatasetSourceShape.Wide, "N_M09", TableLayoutKind.PerPeriodInstance)]
    [InlineData(ReportDatasetSourceShape.MonthRows, "N", TableLayoutKind.PerPeriodInstance)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_sum_over_a_data_set_counts_a_value_of_a_year_sheet_once(
        ReportDatasetSourceShape shape, string september, TableLayoutKind layoutKind)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId, layoutKind: layoutKind);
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
                $"SELECT SUM([Shared]), SUM([September]), COUNT([Shared]) FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            // The shared value stands in one row, not only its sum is right: an average or a count over the data set is right too.
            Assert.Equal((11m, 5m, 1), ((decimal?)sums[0], (decimal?)sums[1], (int)sums[2]!));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The year row is approved only when every month with a value is; otherwise it has the lowest status of them. A shared value counts for
    /// the month that keeps it (January), a month without a value does not count. Statuses: 0 draft, 1 submitted, 2 approved, 3 rejected.
    /// </summary>
    [Theory]
    [InlineData(2, 2, 0, 2)] // March is a draft, but has no value
    [InlineData(2, 0, 2, 0)]
    [InlineData(2, 1, 2, 1)]
    [InlineData(2, 3, 2, 3)]
    [InlineData(0, 2, 2, 0)]
    [InlineData(1, 3, 2, 3)] // rejected is lower than submitted
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task The_status_of_a_year_row_is_the_lowest_of_its_months_with_values(int january, int september, int march, int expected)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1);
            await StatesAsync(doc, v.TableId, (209901, january), (209909, september), (209903, march));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT _PeriodKey, _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((209901, (byte)expected), ((int)row[0]!, (byte)row[1]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The shared number of R2 is a total of the year, made by a formula of the cell or of the row. While September with a value is a draft the
    /// total may change, so its row is not approved though January, which keeps the number, is.
    /// </summary>
    [Theory]
    [InlineData(FormulaScope.Cell)]
    [InlineData(FormulaScope.Row)]
    [Trait("Requirement", "row-formula-readers")]
    public async Task A_total_of_the_year_made_by_a_formula_of_a_row_has_the_lowest_status_of_the_year(FormulaScope scope)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, sharedInR2: scope);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["SHARED"], 7, calculated: true, rowKey: "R2");
            await StatesAsync(doc, v.TableId, (209901, 2), (209909, 0));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT [Shared], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R2'"));

            Assert.Equal((7m, (byte)0), ((decimal)row[0]!, (byte)row[1]!));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>
    /// The row beside such a total keeps a value a person entered. It belongs to January and is approved with it, whatever September is: otherwise
    /// a report of approved numbers loses the row.
    /// </summary>
    [Theory]
    [InlineData(FormulaScope.Row)]
    [InlineData(FormulaScope.Cell)] // the same with a formula of one cell
    [Trait("Requirement", "row-formula-readers")]
    public async Task An_entered_shared_value_beside_a_total_of_a_row_has_the_status_of_its_month(FormulaScope scope)
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1, sharedInR2: scope);
            await AddCellAsync(doc, v.TableId, 209901, v.Cols["SHARED"], 7, calculated: true, rowKey: "R2");
            await StatesAsync(doc, v.TableId, (209901, 2), (209909, 0));
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "PLAIN_M09");

            var rows = await QueryAsync($"SELECT _RowKey, [Shared], _Status FROM rpt.[{view}] WHERE _DocumentId = {doc} ORDER BY _RowKey");

            Assert.Equal([("R1", 11m, (byte)2), ("R2", 7m, (byte)0)], rows.Select(r => ((string)r[0]!, (decimal)r[1]!, (byte)r[2]!)));
        }
        finally
        {
            await StatesAsync(_documents.Count == 0 ? 0 : _documents[^1], 0);
            await CleanupAsync();
        }
    }

    /// <summary>A document whose January was never opened: its rows still stand for the year (its first period), and no value is lost.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_row_that_starts_later_in_the_year_is_not_lost()
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 1, firstMonth: 4);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT _PeriodKey, [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));

            Assert.Equal((209901, 5m), ((int)row[0]!, (decimal)row[1]!));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// A stable view that gives a month's value only in the row of that month (so it is when an older version of the table had another kind of
    /// layout), beside one that repeats it: the year row has it once in both cases. The mark of a recalculation and the last month with a value
    /// (for a permit "in force at the end of the period") come from the months too.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task The_months_of_a_year_row_come_from_their_own_rows(bool repeated)
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 1, firstMonth: 1);
            await ChangeStableViewAsync(tpl, new()
            {
                ["_RecalculatedAfterSubmission"] = "CAST(CASE WHEN w.[_PeriodKey] = 209909 THEN 1 ELSE 0 END AS tinyint)",
                ["N_M09"] = repeated ? "w.[N_M09]" : "CASE WHEN w.[_PeriodKey] = 209909 THEN w.[N_M09] END",
            });
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var row = Assert.Single(await QueryAsync(
                $"SELECT _PeriodKey, [Shared], [September], _RecalculatedAfterSubmission FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"));
            Assert.Equal((209901, 11m, 5m, (byte)1), ((int)row[0]!, (decimal)row[1]!, (decimal)row[2]!, (byte)row[3]!));

            // What the permit date is taken from: September is the last month with a value; without values - the first month.
            var source = (string)(await QueryAsync($"""
                DECLARE @text nvarchar(max), @view int = OBJECT_ID(N'rpt.{Sanitize($"v_{tpl}_S_T")}');
                EXEC rpt.usp_DatasetYearSource N'{tpl}', N'S', N'T', @view, N's', N's.[SHARED] s.[N_M09]', NULL, NULL, @text OUTPUT;
                SELECT @text;
                """))[0][0]!;
            var last = await QueryAsync($"SELECT s._RowKey, s._ValuePeriodKey FROM {source} AS s WHERE s._DocumentId = {doc} ORDER BY s._RowKey");
            Assert.Equal([("R1", 209909), ("R2", 209901)], last.Select(r => ((string)r[0]!, (int)r[1]!)));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>
    /// A report asks for a period or a year and names no project. The rows of a year are put together from twelve months, and still the months of
    /// the other years are not read: one year of three costs about a third of the pages, a year without data next to nothing.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_report_for_one_year_does_not_read_the_others()
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var v = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(v.VersionId, 1);
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            await using (var db = _sql.CreateContext())
            {
                var projectId = await db.Documents.Where(d => d.Id == doc).Select(d => d.ProjectId).FirstAsync();
                for (var month = 0; month < 24; month++)
                {
                    var start = new DateOnly(2097, 1, 1).AddMonths(month);
                    db.Periods.Add(new Period(
                        projectId, PeriodKey.Create(start.Year, start.Month), (byte)start.Month, start, start.AddMonths(1).AddDays(-1)));
                }

                await db.SaveChangesAsync();
            }

            // 402 rows in every month of three years; a shared value in January and one of September in each of 400.
            foreach (var year in new[] { 2097, 2098, 2099 })
            {
                for (var month = 1; month <= 12; month++)
                {
                    var period = (year * 100) + month;
                    var instance = (await InstanceAsync(doc, period, v.TableId)).Instance;
                    var column = month switch { 1 => v.Cols["SHARED"], 9 => v.Cols["N_M09"], _ => 0 };
                    await ExecuteAsync($"""
                        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                        SELECT {period}, NEXT VALUE FOR doc.TableRowSeq, {instance}, CONCAT(N'L', n.N), 10 + n.N, SYSUTCDATETIME()
                          FROM (SELECT TOP (400) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns) AS n;
                        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                        SELECT {period}, r.Id, {column}, {v.TableId}, {year}, 0
                          FROM doc.TableRow AS r WHERE {column} > 0 AND r.PeriodKey = {period} AND r.TableInstanceId = {instance} AND r.RowKey LIKE N'L%';
                        """);
                }
            }

            await GenerateAsync(v.VersionId, routing: false);
            await ExecuteAsync("UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance;");
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var (rows, all) = await PagesAsync($"SELECT COUNT(*), MIN([Shared]) FROM rpt.[{view}]");
            Assert.Equal(3 * 402, rows);
            foreach (var filter in new[] { "_PeriodKey BETWEEN 209801 AND 209812", "_PeriodKey / 100 = 2098" })
            {
                var (found, pages) = await PagesAsync($"SELECT COUNT(*), MIN([Shared]) FROM rpt.[{view}] WHERE {filter}");
                Assert.Equal(402, found);
                Assert.True(pages < all * 0.45, $"{filter}: {pages} pages of {all} for three years");
            }

            var (none, few) = await PagesAsync($"SELECT COUNT(*), MIN([Shared]) FROM rpt.[{view}] WHERE _PeriodKey BETWEEN 209601 AND 209612");
            Assert.Equal(0, none);
            Assert.True(few < all * 0.05, $"a year without data: {few} pages of {all}");
        }
        finally
        {
            await CleanupAsync(209701);
        }
    }

    /// <summary>The number the query gives and the pages it read, the second time: with its plan made and the metadata in memory.</summary>
    private async Task<(int Rows, long Pages)> PagesAsync(string query, string? table = null)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        var pages = 0L;
        connection.InfoMessage += (_, message) =>
        {
            foreach (Match read in Regex.Matches(message.Message, (table is null ? string.Empty : $"'{table}'[^\\n]*?") + "logical reads ([0-9]+)"))
            {
                pages += long.Parse(read.Groups[1].Value, CultureInfo.InvariantCulture);
            }
        };
        var rows = 0;
        for (var time = 0; time < 2; time++)
        {
            pages = 0;
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = "SET STATISTICS IO ON; " + query;
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            rows = reader.GetInt32(0);
            while (await reader.NextResultAsync())
            {
                // The pages come as messages after the rows.
            }
        }

        return (rows, pages);
    }

    /// <summary>A table too wide for a row of a grouping (8,060 bytes): the values are carried as text and come back exactly.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_very_wide_table_gives_exact_values()
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 1, firstMonth: 1);
            await ChangeStableViewAsync(tpl, [], string.Concat(Enumerable.Range(1, 500).Select(
                i => $", CAST(0.1234567890123456 + {i} AS decimal(34, 16)) AS [W{i:000}]")));
            var source = (string)(await QueryAsync($"""
                DECLARE @text nvarchar(max), @view int = OBJECT_ID(N'rpt.{Sanitize($"v_{tpl}_S_T")}'), @used nvarchar(max);
                SET @used = (SELECT N's.' + QUOTENAME(name) + N' ' FROM sys.columns WHERE object_id = @view FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)');
                EXEC rpt.usp_DatasetYearSource N'{tpl}', N'S', N'T', @view, N's', @used, NULL, NULL, @text OUTPUT;
                SELECT @text;
                """))[0][0]!;

            var row = Assert.Single(await QueryAsync(
                $"SELECT s.[W500], s.[N_M09], s.[SHARED], s.[B_M09] FROM {source} AS s WHERE s._DocumentId = {doc} AND s._RowKey = N'R1'"));

            Assert.Equal((500.1234567890123456m, 5m, 11m, null), ((decimal)row[0]!, (decimal)row[1]!, (decimal)row[2]!, (bool?)row[3]));
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>The stable view over the view of the version, with some columns given by an expression and some added.</summary>
    private async Task ChangeStableViewAsync(string template, Dictionary<string, string> expressions, string added = "")
    {
        var stable = Sanitize($"v_{template}_S_T");
        expressions.TryAdd("_TemplateVersion", "CAST(N'1' AS nvarchar(20))"); // the view of one version does not name it
        var columns = await QueryAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{stable}]') ORDER BY column_id");
        var list = string.Join(", ", columns.Select(c => (string)c[0]!).Select(
            name => expressions.TryGetValue(name, out var expression) ? $"{expression} AS [{name}]" : $"w.[{name}]"));
        await ExecuteAsync($"ALTER VIEW rpt.[{stable}] AS SELECT {list}{added} FROM rpt.[{stable}_v1] AS w");
    }

    /// <summary>A copy of the sheet has numbers of its own in every month: none of its rows is left out, and the original stays one row.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_copy_of_the_sheet_keeps_its_rows_of_every_month()
    {
        try
        {
            var (tpl, v, doc) = await YearSheetAsync(layout: 1, firstMonth: 1);
            long copyId;
            await using (var db = _sql.CreateContext())
            {
                var original = new DocumentSheet(doc, await db.TableDefs.Where(t => t.Id == v.TableId).Select(t => t.SheetDefId).FirstAsync());
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                copyId = copy.Id;
            }

            var march = (await InstanceAsync(doc, 209903, v.TableId, copyId)).R1;
            var september = (await InstanceAsync(doc, 209909, v.TableId, copyId)).R1;
            await ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES (209903, {march}, {v.Cols["N_M09"]}, {v.TableId}, 55, 0), (209909, {september}, {v.Cols["N_M09"]}, {v.TableId}, 99, 0)
                """);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            var rows = (await QueryAsync(
                    $"SELECT _SheetCopyOrdinal, _PeriodKey, [September] FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1' "
                    + "ORDER BY _SheetCopyOrdinal, _PeriodKey"))
                .Select(r => ((short)r[0]!, (int)r[1]!, (decimal?)r[2]));

            Assert.Equal([(1, 209901, 5m), (2, 209903, 55m), (2, 209909, 99m)], rows);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>A monthly template: every month keeps its own row, and the text of the view has nothing about years.</summary>
    [Fact]
    [Trait("Requirement", "rpt-shared-value-once")]
    public async Task A_monthly_template_keeps_a_row_for_each_month()
    {
        try
        {
            var (tpl, _, doc) = await YearSheetAsync(layout: 0, firstMonth: 1);
            var view = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M09");

            Assert.Equal(12, (await QueryAsync($"SELECT 1 FROM rpt.[{view}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'")).Count);
            Assert.DoesNotContain("DatasetYear", await DefinitionAsync(view), StringComparison.Ordinal);
            await using var db = _sql.CreateContext();
            Assert.False((await new ReportDatasetViewGenerator(db)
                .DescribeSourceAsync(tpl, "S", "T", ReportDatasetSourceShape.Wide, default)).OneRowAYear);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>Instances from the first month to the last; 11 shared (kept in the first month, if that is January) and 5 in September.</summary>
    private async Task<(string Template, Version Version, long Document)> YearSheetAsync(
        int layout, int firstMonth, int lastMonth = 12, bool computed = false, FormulaScope? sharedInR2 = null)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var v = await AddMixedVersionAsync(templateId, computed, sharedInR2: sharedInR2);
        await SetLayoutAsync(v.VersionId, layout);
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        for (var month = firstMonth; month <= lastMonth; month++)
        {
            var row = (await InstanceAsync(doc, 209900 + month, v.TableId)).R1;
            if (month is 1 or 9)
            {
                await ExecuteAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    VALUES ({209900 + month}, {row}, {v.Cols[month == 1 ? "SHARED" : "N_M09"]}, {v.TableId}, {(month == 1 ? 11 : 5)}, 0)
                    """);
            }
        }

        await GenerateAsync(v.VersionId, routing: false);
        return (tpl, v, doc);
    }

    /// <summary>Approval states of the document, instead of those it had.</summary>
    private Task StatesAsync(long documentId, int tableId, params (int Period, int Status)[] states)
        => StatesAsync(documentId, tableId, keep: false, states);

    private async Task StatesAsync(long documentId, int tableId, bool keep, params (int Period, int Status)[] states)
    {
        if (!keep)
        {
            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {documentId}");
        }

        await using var db = _sql.CreateContext();
        var sheetId = states.Length == 0 ? 0 : await db.TableDefs.Where(t => t.Id == tableId).Select(t => t.SheetDefId).FirstAsync();
        foreach (var (period, _) in states)
        {
            db.ApprovalStates.Add(new ApprovalState(documentId, sheetId, period));
        }

        await db.SaveChangesAsync();
        foreach (var (period, status) in states)
        {
            await ExecuteAsync($"UPDATE wf.ApprovalState SET [Status] = {status} WHERE DocumentId = {documentId} AND SheetDefId = {sheetId} AND PeriodKey = {period}");
        }
    }

    private async Task<string> PublishDatasetAsync(
        string template, ReportDatasetSourceShape shape, string september, string shared = "SHARED", int? from = null, int? to = null,
        DatasetJoinSpec? join = null, DatasetJoinSpec? sharedFrom = null, string table = "T")
    {
        var code = "Once" + Guid.NewGuid().ToString("N")[..10];
        var source = new DatasetSourceSpec(
            null, template, "S", table, shape, from, to, null, null, null,
            new Dictionary<string, DatasetMapSpec>
            {
                ["Shared"] = new(ReportDatasetMapKind.Column, Column: shared, Join: sharedFrom?.Alias),
                ["September"] = new(ReportDatasetMapKind.Column, Column: september, Join: join?.Alias),
            },
            join is null ? null : sharedFrom is null ? [join] : [sharedFrom, join]);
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
