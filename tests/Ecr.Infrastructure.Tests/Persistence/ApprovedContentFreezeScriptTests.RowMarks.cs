// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedContentFreezeScriptTests.RowMarks.cs
using System.Data;
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: the same script works out from the row journal which rows an old approval holds, and lists every row that needs a look. It writes
/// the mark only: rows and values stay.
/// </summary>
/// <remarks>
/// Mutations of the script: <c>Low</c> as the mark, no condition on the row of the month itself, no check of entered
/// values, template rows not left out - each is red here.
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
        await AddRowAsync(y, "PERMIT", journalled: null);
        await AddRowAsync(y, "TEMPLATE", journalled: null, ofTemplate: true);
        // January got the row again under a new id; November has had it all the time, so it is not on the list.
        await ExecuteAsync($"UPDATE doc.TableRow SET Id = NEXT VALUE FOR doc.TableRowSeq WHERE PeriodKey = {FirstMonth} AND Id = {again.InFirstMonth};");
        await ApproveYearAsync(y, ApprovedAt);
        var before = await RowsAsync(y);

        var list = await RunAsync("DryRun", "");

        Assert.Equal(
            [("NOMIRROR", "notInMonth"), ("UNKNOWN", "cannotTell"), ("LATE", "addedLater"), ("PERMIT", "addedLater")], Findings(list, y));
        Assert.Null(await MarkAsync(y));

        await RunAsync("Apply", TokenOf(list));

        var mark = Assert.NotNull(await MarkAsync(y));
        Assert.InRange(mark, unknown.InMonth, late.InFirstMonth - 1);
        Assert.Equal(before, await RowsAsync(y));
        Assert.Equal(0, (int)(await RunAsync("DryRun", "")).Tables[^1].Rows[0]["RowMarks"]);
    }

    /// <summary>The month holds somebody's value in a late row: it is not taken away, so every row of that month goes on counting.</summary>
    [Fact]
    public async Task A_month_with_a_value_entered_in_a_later_row_is_only_listed()
    {
        var y = await ArrangeYearAsync();
        await AddRowAsync(y, "OLD", journalled: -2);
        await AddRowAsync(y, "LATE1", journalled: 1);
        var filled = await AddRowAsync(y, "LATE2", journalled: 1);
        await ApproveYearAsync(y, ApprovedAt);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            VALUES ({LaterMonth}, {filled.InMonth}, {y.ColumnDefIds[0]}, {y.TableDefId}, 5);
            """);

        var list = await RunAsync("DryRun", "");
        Assert.Equal([("LATE1", "hasValues"), ("LATE2", "hasValues")], Findings(list, y));

        await RunAsync("Apply", TokenOf(list));
        Assert.True(await MarkAsync(y) > filled.InMonth);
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

    private static List<(string? Key, string Finding)> Findings(DataSet list, TestDocument y)
        => [.. list.Tables[^2].AsEnumerable()
            .Where(r => (long)r["DocumentId"] == y.DocumentId && (int)r["PeriodKey"] == LaterMonth)
            .Select(r => (r["RowKey"] as string, (string)r["Finding"]))];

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

    private Task ApproveYearAsync(TestDocument y, DateTime? at)
        => ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({y.DocumentId}, {y.SheetDefId}, {LaterMonth}, 2, {(at is { } t ? $"'{t:yyyy-MM-ddTHH:mm:ss}'" : "NULL")});
            """);

    private async Task<long?> MarkAsync(TestDocument y)
    {
        var mark = await LongAsync($"SELECT ISNULL(MAX(ApprovedRowMark), -1) FROM wf.ApprovalState WHERE DocumentId = {y.DocumentId}");
        return mark < 0 ? null : mark;
    }

    private Task<long> RowsAsync(TestDocument y)
        => LongAsync($"""
            SELECT ISNULL(SUM(CAST(CHECKSUM(r.PeriodKey, r.Id, r.RowKey, r.IsDeleted, CAST(r.RowVersion AS bigint)) AS bigint)), 0)
              FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {y.DocumentId}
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
