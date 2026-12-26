// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedContentFreezeScriptTests.RowMarks.cs
using System.Data;
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: the same script works out from the row journal which rows an old approval holds, and lists every row that needs a look. Rows added
/// to the year after the approval are hidden in the month and recorded, so that reopening it can show them again.
/// </summary>
/// <remarks>
/// Mutations of the script: <c>Low</c> as the mark, no condition on the row of the month itself, no check of entered
/// values, template rows not left out, rows hidden without a record or in the first month too, the known mark not looked at - each is red here.
/// </remarks>
public sealed partial class ApprovedContentFreezeScriptTests
{
    private const int FirstMonth = 204701;
    private const int LaterMonth = 204711;

    /// <summary>After everything other tests put into the journal: it cannot be cleared.</summary>
    private static readonly DateTime ApprovedAt = new(2047, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_mark_comes_from_the_row_journal_and_the_list_names_the_rows()
    {
        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "NOMIRROR", journalled: -2, inMonth: false);
        await AddRowAsync(y, "OLD", journalled: -2);
        var again = await AddRowAsync(y, "AGAIN", journalled: -2);
        var unknown = await AddRowAsync(y, "UNKNOWN", journalled: null);
        var late = await AddRowAsync(y, "LATE", journalled: 1);
        var permit = await AddRowAsync(y, "PERMIT", journalled: null);
        await AddRowAsync(y, "TEMPLATE", journalled: null, ofTemplate: true);
        // January got the row again under a new id; November has had it all the time, so it is not on the list.
        await ExecuteAsync($"UPDATE doc.TableRow SET Id = NEXT VALUE FOR doc.TableRowSeq WHERE PeriodKey = {FirstMonth} AND Id = {again.InFirstMonth};");
        await ApproveYearAsync(y, ApprovedAt);
        long[] later = [late.InMonth, permit.InMonth];
        var before = await RowsAsync(y, later);
        var all = await RowsAsync(y);

        var list = await RunAsync("DryRun", "");

        Assert.Equal(
            [("NOMIRROR", "notInMonth"), ("UNKNOWN", "cannotTell"), ("LATE", "addedLater"), ("PERMIT", "addedLater")], Findings(list, y));
        Assert.Equal(["LATE", "PERMIT"], ToBeHidden(list, y));
        Assert.Equal(2, (int)list.Tables[^1].Rows[0]["HiddenRows"]);
        Assert.Null(await MarkAsync(y));
        Assert.Equal(all, await RowsAsync(y));
        Assert.Empty(await HiddenAsync(y));

        await RunAsync("Apply", TokenOf(list));

        var mark = Assert.NotNull(await MarkAsync(y));
        Assert.InRange(mark, unknown.InMonth, late.InFirstMonth - 1);
        // The rows of the year in January and every other row of November stay as they are, to the version.
        Assert.Equal(before, await RowsAsync(y, later));
        Assert.Equal(later, await HiddenAsync(y));

        // The second time there is nothing left to do.
        var rest = await RunAsync("DryRun", "");
        Assert.Equal(0, (int)rest.Tables[^1].Rows[0]["RowMarks"]);
        Assert.Equal(0, (int)rest.Tables[^1].Rows[0]["HiddenRows"]);
        await RunAsync("Apply", TokenOf(rest));
        Assert.Equal(mark, await MarkAsync(y));
        Assert.Equal(later, await HiddenAsync(y));
    }

    /// <summary>In the first month the rows are those of the whole year: hidden there, they would be gone from the year.</summary>
    [Fact]
    public async Task The_first_month_lists_its_later_rows_and_keeps_them()
    {
        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "OLD", journalled: -2);
        var late = await AddRowAsync(y, "LATE", journalled: 1);
        await ApproveYearAsync(y, ApprovedAt, FirstMonth);
        var all = await RowsAsync(y);

        var list = await RunAsync("DryRun", "");
        Assert.Equal([("LATE", "addedLater")], Findings(list, y, FirstMonth));
        Assert.Empty(ToBeHidden(list, y));
        await RunAsync("Apply", TokenOf(list));

        Assert.True(await MarkAsync(y) < late.InFirstMonth);
        Assert.Equal(all, await RowsAsync(y));
        Assert.Empty(await HiddenAsync(y));
    }

    /// <summary>A month that already has its mark, but got rows after it: the build before this one still added them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_marked_month_with_later_rows_is_put_right_too(bool filled)
    {
        var y = await ArrangeYearAsync();
        var old = await AddRowAsync(y, "OLD", journalled: -2);
        await ApproveYearAsync(y, ApprovedAt);
        await RunAsync("Apply", TokenOf(await RunAsync("DryRun", "")));
        var mark = Assert.NotNull(await MarkAsync(y));
        Assert.True(mark > old.InMonth);
        var late = await AddRowAsync(y, "LATE", journalled: null);
        if (filled)
        {
            await EnterValueAsync(y, late.InMonth);
        }

        var list = await RunAsync("DryRun", "");
        Assert.Equal([("LATE", filled ? "hasValues" : "addedLater")], Findings(list, y));
        await RunAsync("Apply", TokenOf(list));

        // A value somebody entered stays in the month, so the month holds that row from now on.
        Assert.Equal(filled ? [] : [late.InMonth], await HiddenAsync(y));
        Assert.Equal(filled, await MarkAsync(y) > late.InMonth);
        Assert.Empty(Findings(await RunAsync("DryRun", ""), y));
    }

    /// <summary>The month holds somebody's value in a late row: that row stays and goes on counting, an empty one beside it does not.</summary>
    [Fact]
    public async Task A_later_row_with_an_entered_value_stays_in_the_month()
    {
        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "OLD", journalled: -2);
        var empty = await AddRowAsync(y, "LATE1", journalled: 1);
        var filled = await AddRowAsync(y, "LATE2", journalled: 1);
        await ApproveYearAsync(y, ApprovedAt);
        await EnterValueAsync(y, filled.InMonth);

        var list = await RunAsync("DryRun", "");
        Assert.Equal([("LATE1", "addedLater"), ("LATE2", "hasValues")], Findings(list, y));

        await RunAsync("Apply", TokenOf(list));
        Assert.True(await MarkAsync(y) > filled.InMonth);
        Assert.Equal([empty.InMonth], await HiddenAsync(y));
    }

    /// <summary>
    /// A hidden row had calculated numbers: a calculated cell, a result and a status of the current run. Reports read none of them any
    /// more, and all of them again when the row is shown.
    /// </summary>
    /// <remarks>
    /// area-f-owner-month-once: the calculated cell stands in a column of November. It used to stand in a column common to the year, whose number
    /// belongs to January: the report had a line of it in November without a number (January held none), and now has no such line. That a common number is not lost
    /// is asked here as well: it stands once, under January, whatever is hidden in November.
    /// </remarks>
    [Fact]
    public async Task Reports_leave_out_the_calculated_numbers_of_a_hidden_row()
    {
        var y = await ArrangeYearAsync();
        var old = await AddRowAsync(y, "OLD", journalled: -2);
        var late = await AddRowAsync(y, "LATE", journalled: 1);
        await ApproveYearAsync(y, ApprovedAt);
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = {LaterMonth % 100} WHERE Id = {y.ColumnDefIds[0]};");
        await CalculateAsync(y, old.InMonth, late.InMonth);
        // A number common to the year, kept in January, and old copies of it in November.
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT PeriodKey, Id, {y.ColumnDefIds[1]}, {y.TableDefId}, CASE PeriodKey WHEN {FirstMonth} THEN 7 ELSE 9 END, 1 FROM doc.TableRow
             WHERE (PeriodKey = {FirstMonth} AND Id IN ({old.InFirstMonth}, {late.InFirstMonth}))
                OR (PeriodKey = {LaterMonth} AND Id IN ({old.InMonth}, {late.InMonth}));
            """);
        string[] common = [$"{FirstMonth} LATE 7", $"{FirstMonth} OLD 7"];
        Assert.Equal(common, await CommonNumbersAsync(y));
        Assert.Equal(["LATE cell", "LATE result", "LATE status", "OLD cell", "OLD result", "OLD status"], await ReportedAsync(y));

        await RunAsync("Apply", TokenOf(await RunAsync("DryRun", "")));

        Assert.Equal([late.InMonth], await HiddenAsync(y));
        Assert.Equal(["OLD cell", "OLD result", "OLD status"], await ReportedAsync(y));
        Assert.Equal(common, await CommonNumbersAsync(y));
        await ReportReaderSeesOneRowAsync(y);

        await using (var db = sql.CreateContext())
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == y.DocumentId);
            await new WorkflowStore(db).ShowHiddenRowsAsync(state, CancellationToken.None);
            await transaction.CommitAsync();
        }

        Assert.Equal(6, (await ReportedAsync(y)).Count);
    }

    /// <summary>SSRS reads as <c>rpt_reader</c>: SELECT on the schema rpt and nothing on wf or doc. The hidden list must not ask for more.</summary>
    private async Task ReportReaderSeesOneRowAsync(TestDocument y)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF USER_ID(N'rpt_probe') IS NULL CREATE USER rpt_probe WITHOUT LOGIN;
            ALTER ROLE rpt_reader ADD MEMBER rpt_probe;
            EXECUTE AS USER = N'rpt_probe';
            """;
        await command.ExecuteNonQueryAsync();
        try
        {
            foreach (var view in new[] { "v_CalculationResult", "v_CalculationRowStatus" })
            {
                command.CommandText = $"SELECT COUNT(*) FROM rpt.{view} WHERE DocumentId = {y.DocumentId} AND PeriodKey = {LaterMonth}";
                Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);
            }

            command.CommandText = "SELECT COUNT(*) FROM wf.ApprovedHiddenRow";
            Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync())).Number);
        }
        finally
        {
            command.CommandText = "REVERT;";
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// The list compares row keys as the rows do (another collation would convert them, or refuse two keys as one), and a hidden row is
    /// a row of the month of its approval, never of the first month, which holds the rows of the year.
    /// </summary>
    [Fact]
    public async Task The_list_of_hidden_rows_has_the_keys_and_the_month_of_the_rows()
    {
        Assert.Equal(1, await LongAsync("""
            SELECT COUNT(DISTINCT CONCAT(collation_name, N' ', max_length)) FROM sys.columns
             WHERE (name = N'RowKey' AND object_id IN (OBJECT_ID(N'rpt.fn_HiddenRows'), OBJECT_ID(N'doc.TableRow'), OBJECT_ID(N'arc.TableRow'),
                                                       OBJECT_ID(N'calc.CalculationRowStatus')))
                OR (name = N'SourceRowKey' AND object_id = OBJECT_ID(N'calc.CalculationResult'))
            """));

        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "OLD", journalled: -2);
        var late = await AddRowAsync(y, "LATE", journalled: 1);
        await ApproveYearAsync(y, ApprovedAt);
        await RunAsync("Apply", TokenOf(await RunAsync("DryRun", "")));

        Assert.Equal([late.InMonth], await HiddenAsync(y));
        await using var db = sql.CreateContext();
        Assert.Equal([$"{LaterMonth} LATE"], await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(h.PeriodKey, N' ', h.RowKey) AS Value
              FROM rpt.fn_HiddenRows() AS h
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = h.PeriodKey AND ti.Id = h.TableInstanceId
             WHERE ti.DocumentId = {y.DocumentId}
            """).ToListAsync());
    }

    private Task CalculateAsync(TestDocument y, params long[] rowIds)
        => ExecuteAsync($"""
            DECLARE @tag nvarchar(40) = N'HID' + LEFT(REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N''), 12), @methodology int, @version int, @run bigint;
            INSERT INTO calc.Methodology (Code, NameL10n) VALUES (@tag, N'{"{"}"en":"Hidden rows"{"}"}');
            SET @methodology = SCOPE_IDENTITY();
            INSERT INTO calc.MethodologyVersion
                   (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, Engine, PublishedAt, EffectiveFrom, ChangeReason)
            VALUES (@methodology, N'1.0', 1, {(int)TemplateVersionStatus.Published}, SYSUTCDATETIME(), 1, {(int)MethodologyEngine.Script},
                    SYSUTCDATETIME(), '2026-01-01', N'test');
            SET @version = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({y.ProjectId}, {LaterMonth}, {y.DocumentId}, N'Current', SYSUTCDATETIME(), SYSUTCDATETIME());
            SET @run = SCOPE_IDENTITY();
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT PeriodKey, Id, {y.ColumnDefIds[0]}, {y.TableDefId}, 5, 1 FROM doc.TableRow
             WHERE PeriodKey = {LaterMonth} AND Id IN ({string.Join(", ", rowIds)});
            INSERT INTO calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, @run, @version, PeriodKey, {y.DocumentId}, RowKey, N'OUT', 5, u.Id, TableInstanceId
              FROM doc.TableRow CROSS JOIN (SELECT MIN(Id) AS Id FROM uom.Unit) u
             WHERE PeriodKey = {LaterMonth} AND doc.TableRow.Id IN ({string.Join(", ", rowIds)});
            INSERT INTO calc.CalculationRowStatus (CalculationRunId, TableInstanceId, RowKey, MethodologyId, DocumentId, PeriodKey, Reason)
            SELECT @run, TableInstanceId, RowKey, @methodology, {y.DocumentId}, PeriodKey, 0 FROM doc.TableRow
             WHERE PeriodKey = {LaterMonth} AND Id IN ({string.Join(", ", rowIds)});
            """);

    /// <summary>
    /// The list of hidden rows is read once per query. Asked for every result, it costs two reads each even when it is empty, and the
    /// reports of a year have hundreds of thousands of results.
    /// </summary>
    [Fact]
    public async Task Reports_read_the_hidden_rows_once_and_not_for_every_result()
    {
        const int results = 2000;
        var y = await ArrangeYearAsync();
        var old = await AddRowAsync(y, "OLD", journalled: -2);
        var late = await AddRowAsync(y, "LATE", journalled: 1);
        await ApproveYearAsync(y, ApprovedAt);
        await CalculateAsync(y, old.InMonth, late.InMonth);
        await ExecuteAsync($"""
            INSERT INTO calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.CalculationRunId, r.MethodologyVersionId, r.PeriodKey, r.DocumentId, r.SourceRowKey,
                   CONCAT(N'OUT', n.Number), 5, r.UnitId, r.TableInstanceId
              FROM calc.CalculationResult AS r
             CROSS JOIN (SELECT TOP ({results}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS Number FROM sys.all_columns) AS n
             WHERE r.PeriodKey = {LaterMonth} AND r.DocumentId = {y.DocumentId} AND r.SourceRowKey = N'OLD';
            """);

        var nothingHidden = await RowReadsAsync(y);
        await RunAsync("Apply", TokenOf(await RunAsync("DryRun", "")));
        Assert.Equal([late.InMonth], await HiddenAsync(y));
        var oneHidden = await RowReadsAsync(y);

        foreach (var (level, reads) in nothingHidden.Concat(oneHidden))
        {
            Assert.True(reads < results / 10, $"{reads} logical reads of rows and approvals for {results} results at level {level}.");
        }
    }

    /// <summary>Reads of the hidden list, the rows and the approvals by the results view; the levels of SQL Server 2019 and 2022.</summary>
    private async Task<List<(int Level, long Reads)>> RowReadsAsync(TestDocument y)
    {
        var found = new List<(int, long)>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new System.Text.StringBuilder();
        connection.InfoMessage += (_, e) => messages.AppendLine(e.Message);
        foreach (var level in new[] { 150, 160 })
        {
            messages.Clear();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                IF EXISTS (SELECT 1 FROM sys.dm_exec_valid_use_hints WHERE name = N'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}')
                BEGIN
                    SET STATISTICS IO ON;
                    EXEC (N'SELECT COUNT_BIG(*) FROM rpt.v_CalculationResult WHERE DocumentId = {y.DocumentId} AND PeriodKey = {LaterMonth}
                            OPTION (RECOMPILE, USE HINT(''QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}''))');
                    SET STATISTICS IO OFF;
                END
                """;
            await command.ExecuteNonQueryAsync();
            if (messages.Length == 0)
            {
                continue; // this server does not have the level yet
            }

            var reads = System.Text.RegularExpressions.Regex
                .Matches(messages.ToString(), @"Table '(?:ApprovedHiddenRow|ApprovalState|TableRow)'\. Scan count \d+, logical reads (\d+)")
                .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            output.WriteLine($"level {level}: {reads} logical reads of rows and approvals");
            found.Add((level, reads));
        }

        Assert.NotEmpty(found);
        return found;
    }

    private async Task<List<string>> ReportedAsync(TestDocument y)
    {
        await using var db = sql.CreateContext();
        return await db.Database.SqlQuery<string>($"""
            SELECT RowKey + N' cell' AS Value FROM rpt.v_DocumentCells WHERE DocumentId = {y.DocumentId} AND PeriodKey = {LaterMonth}
            UNION ALL SELECT SourceRowKey + N' result' FROM rpt.v_CalculationResult WHERE DocumentId = {y.DocumentId} AND PeriodKey = {LaterMonth}
            UNION ALL SELECT RowKey + N' status' FROM rpt.v_CalculationRowStatus WHERE DocumentId = {y.DocumentId} AND PeriodKey = {LaterMonth}
            ORDER BY Value
            """).ToListAsync();
    }

    /// <summary>What the report has for the column common to the year, in any month.</summary>
    private async Task<List<string>> CommonNumbersAsync(TestDocument y)
    {
        await using var db = sql.CreateContext();
        return await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(c.PeriodKey, N' ', c.RowKey, N' ', CAST(c.ValueNumeric AS int)) AS Value
              FROM rpt.v_DocumentCells AS c
             WHERE c.DocumentId = {y.DocumentId} AND c.ColumnCode = (SELECT cd.Code FROM cfg.ColumnDef AS cd WHERE cd.Id = {y.ColumnDefIds[1]})
             ORDER BY Value
            """).ToListAsync();
    }

    /// <summary>Nothing is known about the time before the journal: one line for the month, and nothing counts as later.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approval_the_journal_does_not_reach_takes_the_present_mark(bool hasTime)
    {
        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "ONE", journalled: 1);
        var last = await AddRowAsync(y, "TWO", journalled: 1);
        await ApproveYearAsync(y, hasTime ? new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null);

        var list = await RunAsync("DryRun", "");
        Assert.Equal([(null, "journalStartsLater")], Findings(list, y));

        await RunAsync("Apply", TokenOf(list));
        Assert.True(await MarkAsync(y) > last.InMonth);
    }

    /// <summary>An approval that already has its bindings (an earlier run of the script) still gets a mark, and keeps the bindings.</summary>
    [Fact]
    public async Task An_approval_with_bindings_gets_only_the_mark()
    {
        var y = await ArrangeYearAsync();
        await ApproveYearAsync(y, ApprovedAt);
        await ExecuteAsync($"""
            INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash) VALUES ({y.SheetDefId}, HASHBYTES('SHA2_256', N'earlier'));
            UPDATE wf.ApprovalState SET ApprovedBindingSetId = SCOPE_IDENTITY() WHERE DocumentId = {y.DocumentId};
            """);
        await using (var db = sql.CreateContext())
        {
            Assert.True(await new ApprovedContentStore(db).CountWithoutRowMarkAsync(CancellationToken.None) >= 1);
        }

        await RunAsync("Apply", TokenOf(await RunAsync("DryRun", "")));

        Assert.NotNull(await MarkAsync(y));
        Assert.Equal(1, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalState a JOIN cfg.ApprovedBindingSet s ON s.Id = a.ApprovedBindingSetId
             WHERE a.DocumentId = {y.DocumentId} AND s.ContentHash = HASHBYTES('SHA2_256', N'earlier')
            """));
        await using var after = sql.CreateContext();
        Assert.Equal(0, await new ApprovedContentStore(after).CountWithoutRowMarkAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_row_that_appeared_after_the_list_asks_for_a_new_list()
    {
        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "OLD", journalled: -2);
        await ApproveYearAsync(y, ApprovedAt);
        var token = TokenOf(await RunAsync("DryRun", ""));
        await AddRowAsync(y, "LATE", journalled: 1);

        Assert.Equal(51904, (await Assert.ThrowsAsync<SqlException>(() => RunAsync("Apply", token))).Number);
        Assert.Null(await MarkAsync(y));
    }

    private static string TokenOf(DataSet list) => (string)list.Tables[^1].Rows[0]["Token"];

    private static List<(string? Key, string Finding)> Findings(DataSet list, TestDocument y, int month = LaterMonth)
        => [.. list.Tables[^2].AsEnumerable()
            .Where(r => (long)r["DocumentId"] == y.DocumentId && (int)r["PeriodKey"] == month)
            .Select(r => (r["RowKey"] as string, (string)r["Finding"]))];

    private static List<string> ToBeHidden(DataSet list, TestDocument y)
        => [.. list.Tables[^2].AsEnumerable()
            .Where(r => (long)r["DocumentId"] == y.DocumentId && (int)r["Hide"] == 1)
            .Select(r => (string)r["RowKey"])];

    /// <summary>Rows of the document that are hidden AND recorded; a row that is only one of the two is a fault.</summary>
    private async Task<List<long>> HiddenAsync(TestDocument y)
    {
        await using var db = sql.CreateContext();
        var recorded = await db.ApprovedHiddenRows
            .Where(h => db.ApprovalStates.Any(s => s.Id == h.ApprovalStateId && s.DocumentId == y.DocumentId))
            .Select(h => h.TableRowId).Order().ToListAsync();
        var deleted = await db.TableRows
            .Where(r => r.IsDeleted && db.TableInstances.Any(
                i => i.PeriodKeyValue == r.PeriodKeyValue && i.Id == r.TableInstanceId && i.DocumentId == y.DocumentId))
            .Select(r => r.Id).Order().ToListAsync();
        Assert.Equal(deleted, recorded);
        return recorded;
    }

    private Task EnterValueAsync(TestDocument y, long rowId)
        => ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            VALUES ({LaterMonth}, {rowId}, {y.ColumnDefIds[0]}, {y.TableDefId}, 5);
            """);

    /// <summary>A document of a year version with its rows in January and an opened November.</summary>
    private async Task<TestDocument> ArrangeYearAsync()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, FirstMonth, LaterMonth);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var y = await builder.BuildAsync(
            FirstMonth, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.PerPeriodInstance);
        await builder.AddPeriodAsync(y, new PeriodKey(LaterMonth));
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {y.TemplateVersionId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({LaterMonth}, NEXT VALUE FOR doc.TableInstanceSeq, {y.DocumentId}, {y.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME());
            """);
        return y;
    }

    /// <summary>A row of the year as the product writes it: in January, then in November, both in the journal.</summary>
    private async Task<(long InFirstMonth, long InMonth)> AddRowAsync(
        TestDocument y, string key, int? journalled, bool inMonth = true, bool ofTemplate = false)
    {
        int? rowDefId = null;
        if (ofTemplate)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var def = new RowDef(
                y.TableDefId, RowKey.Create(key), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = key }), RowKind.Item);
            db.RowDefs.Add(def);
            await db.SaveChangesAsync();
            rowDefId = def.Id;
        }

        var ids = new List<long>();
        foreach (var month in inMonth ? new[] { FirstMonth, LaterMonth } : [FirstMonth])
        {
            var id = await LongAsync("SELECT NEXT VALUE FOR doc.TableRowSeq");
            await ExecuteAsync($"""
                DECLARE @instance bigint = (SELECT Id FROM doc.TableInstance WHERE PeriodKey = {month} AND DocumentId = {y.DocumentId} AND TableDefId = {y.TableDefId});
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                VALUES ({month}, {id}, @instance, N'{key}', {rowDefId?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}, 1, SYSUTCDATETIME());
                """);
            if (journalled is { } hours)
            {
                await ExecuteAsync($"""
                    INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                    SELECT '{ApprovedAt.AddHours(hours):yyyy-MM-ddTHH:mm:ss}', {y.DocumentId}, {month}, TableInstanceId, {y.TableDefId}, Id, RowKey, 1, 1, N'UserEdit'
                      FROM doc.TableRow WHERE PeriodKey = {month} AND Id = {id};
                    """);
            }

            ids.Add(id);
        }

        return (ids[0], ids[^1]);
    }

    private Task ApproveYearAsync(TestDocument y, DateTime? at, int month = LaterMonth)
        => ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({y.DocumentId}, {y.SheetDefId}, {month}, 2, {(at is { } t ? $"'{t:yyyy-MM-ddTHH:mm:ss}'" : "NULL")});
            """);

    private async Task<long?> MarkAsync(TestDocument y)
    {
        var mark = await LongAsync($"SELECT ISNULL(MAX(ApprovedRowMark), -1) FROM wf.ApprovalState WHERE DocumentId = {y.DocumentId}");
        return mark < 0 ? null : mark;
    }

    private Task<long> RowsAsync(TestDocument y, params long[] without)
        => LongAsync($"""
            SELECT ISNULL(SUM(CAST(CHECKSUM(r.PeriodKey, r.Id, r.RowKey, r.IsDeleted, CAST(r.RowVersion AS bigint)) AS bigint)), 0)
              FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {y.DocumentId} AND r.Id NOT IN (0{string.Concat(without.Select(id => $", {id}"))})
            """);

    private async Task<long> LongAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
