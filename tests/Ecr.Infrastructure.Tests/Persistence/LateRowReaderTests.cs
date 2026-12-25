// tests/Ecr.Infrastructure.Tests/Persistence/LateRowReaderTests.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: <c>GetLateRowIdsAsync</c> answers for the rows of the first month of the year as <see cref="LateRowRule"/> does, with one command
/// for any number of tables; and what the two new statements of the row store read.
/// </summary>
/// <remarks>
/// MUTATIONS in <c>LateRowReader</c>: without the state, the mode of the version, the mark, the row of the template, or the condition
/// on the layout - each is red here. The same in <c>rpt.fn_LateRow</c>, and there also without the copy or the earlier month.
/// </remarks>
[Collection("SqlServer")]
[Trait("Requirement", "R4-approved-rows")]
public sealed class LateRowReaderTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Jan = 202601;
    private const int Nov = 202611;

    private static readonly DateTime Now = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(DocumentStatus.Approved, WorkflowMode.SubmitApprove, true)]
    [InlineData(DocumentStatus.Approved, WorkflowMode.SubmitApprove, false)]
    [InlineData(DocumentStatus.Approved, WorkflowMode.None, true)]
    [InlineData(DocumentStatus.Submitted, WorkflowMode.SubmitApprove, true)]
    [InlineData(DocumentStatus.Draft, WorkflowMode.SubmitApprove, true)]
    public async Task The_answer_is_that_of_the_rule(DocumentStatus status, WorkflowMode workflow, bool markIsKnown)
    {
        var w = await ArrangeAsync(tables: 1, rows: 2, late: 3, status, markIsKnown, november: true);
        await SetVersionAsync(w, workflow, TemplateLayout.YearWithMonthColumns);
        var (mark, rows) = await RowsAsync(w);
        var approval = new SheetMonthApproval(w.First.SheetDefId, null, Jan, status, workflow, mark);
        var expected = rows
            .Where(r => LateRowRule.IsLate(
                approval, new RowOfYear(w.First.SheetDefId, null, r.Id, new Dictionary<int, long>()) { IsTemplateRow = r.RowDefId is not null }))
            .Select(r => r.Id)
            .Order()
            .ToList();

        Assert.Equal(status == DocumentStatus.Approved && workflow != WorkflowMode.None && markIsKnown ? 3 : 0, expected.Count);
        Assert.Equal(expected, await LateAsync(w, LateRowsOf.Month));

        // The page of a yearly document shows the rows of the year; one with a table per month does not. The report views say the same.
        Assert.Empty(await LateAsync(w, LateRowsOf.Page));
        Assert.Empty(await LateInReportsAsync(w, copyId: null, Jan));
        await SetVersionAsync(w, workflow, TemplateLayout.PerMonthCopies);
        Assert.Equal(expected, await LateAsync(w, LateRowsOf.Page));
        Assert.Equal(expected, await LateInReportsAsync(w, copyId: null, Jan));

        // Not in a copy of the sheet and not in a month that has an earlier one in its year: November's rows, all above the mark.
        Assert.Empty(await LateInReportsAsync(w, copyId: 1, Jan));
        await using (var db = w.Builder.CreateContext())
        {
            Assert.InRange(await AddAsync(Store(db, w), w), 1, int.MaxValue);
        }

        Assert.Empty(await LateInReportsAsync(w, copyId: null, Nov));
    }

    /// <summary>Another month never gets such rows; without month columns there are none, and nothing is asked.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Nothing_is_asked_where_no_late_row_is_possible()
    {
        var w = await ArrangeAsync(tables: 1, rows: 1, late: 1, DocumentStatus.Approved, markIsKnown: true);

        Assert.Equal(0, (await MeasureAsync(() => LateAsync(w, LateRowsOf.Page, allVersions: false))).Total);
        await using var db = w.Builder.CreateContext();
        Assert.Empty(await new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now))
            .GetLateRowIdsAsync([w.First.TableInstanceId], new PeriodKey(Jan), LateRowsOf.Month, default));
        Assert.Single(await LateAsync(w, LateRowsOf.Month, allVersions: false));
    }

    /// <summary>
    /// The price: a seek per table and the row itself for each row later than the mark (no index holds <c>RowDefId</c>). The rows from
    /// before the approval are never looked up, and no other table is read once per row. The depth comes from the database, so rows that
    /// neighbour classes left behind are counted and not guessed.
    /// </summary>
    [Theory]
    [InlineData(150)]
    [InlineData(160)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task One_command_for_any_number_of_tables_and_rows(int level)
    {
        await using var restore = await AtLevelAsync(level);
        var small = await ArrangeAsync(tables: 1, rows: 1, late: 1, DocumentStatus.Approved, markIsKnown: true);
        var large = await ArrangeAsync(tables: 6, rows: 200, late: 40, DocumentStatus.Approved, markIsKnown: true);

        Assert.Equal(1, (await MeasureAsync(async () => Assert.Single(await LateAsync(small, LateRowsOf.Month)))).Total);
        Assert.Equal(1, (await MeasureAsync(async () => Assert.Equal(240, (await LateAsync(large, LateRowsOf.Month)).Count))).Total);

        var depth = await RowDepthAsync();
        var one = await TableReadsAsync(small);
        var many = await TableReadsAsync(large);
        output.WriteLine($"level {level}, depth {depth}: 1 table: {Text(one)}");
        output.WriteLine($"level {level}, depth {depth}: 6 tables: {Text(many)}");

        // Per table a seek; per row after the mark (the late ones and the later row of the template) the row itself. Two look-ups
        // are allowed for each: ten pages were measured for one table where one look-up makes nine. Rows from before the approval may be passed in the index, where a page holds far more than ten of them, and are never looked up.
        Assert.InRange(one.GetValueOrDefault("TableRow"), 1, Allowed(tables: 1, rows: 1, late: 1));
        Assert.InRange(many.GetValueOrDefault("TableRow"), 1, Allowed(tables: 6, rows: 200, late: 40));

        // No other table is read once per late row, whichever plan the server takes for tables this small.
        Assert.Empty(many
            .Where(t => t.Key != "TableRow" && t.Value - one.GetValueOrDefault(t.Key) >= 6 * 40)
            .Select(t => $"{t.Key}: {t.Value} reads, {one.GetValueOrDefault(t.Key)} for one table"));

        long Allowed(int tables, int rows, int late)
            => tables * (depth + 3 + (2 * (late + 1) * depth) + ((rows + late + 1) / 10));

        static string Text(Dictionary<string, long> reads) => string.Join(", ", reads.Select(t => $"{t.Key} {t.Value}"));
    }

    /// <summary>The rows a returned month lacks: the number of commands and the reads.</summary>
    [Theory]
    [InlineData(150)]
    [InlineData(160)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Missing_rows_of_the_year_are_added_with_the_same_commands(int level)
    {
        await using var restore = await AtLevelAsync(level);
        var small = await ArrangeAsync(tables: 1, rows: 1, late: 0, DocumentStatus.Draft, markIsKnown: false, november: true);
        var large = await ArrangeAsync(tables: 6, rows: 200, late: 0, DocumentStatus.Draft, markIsKnown: false, november: true);

        var totals = new List<int>();
        foreach (var w in new[] { small, large })
        {
            var expected = (await RowsAsync(w)).Rows.Count;
            var reads = 0L;
            totals.Add((await MeasureAsync(async () =>
                reads = await ReadsAsync(w, async store => Assert.Equal(expected, await AddAsync(store, w))))).Total);
            output.WriteLine($"level {level}: missing rows, {w.Tables.Count} table(s), {expected} rows: {totals[^1]} commands, {reads} logical reads");

            // Nothing is missing the second time.
            output.WriteLine($"  again: {await ReadsAsync(w, async store => Assert.Equal(0, await AddAsync(store, w)))} logical reads");
        }

        Assert.Equal(totals[0], totals[1]);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The optimizer of an older server; a server that does not know the level keeps its own.</summary>
    private async Task<IAsyncDisposable> AtLevelAsync(int level)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var own = await db.Database
            .SqlQuery<int>($"SELECT CAST(compatibility_level AS int) AS Value FROM sys.databases WHERE database_id = DB_ID()").SingleAsync();
        await SetLevelAsync(Math.Min(level, own));
        return new Restore(() => SetLevelAsync(own));
    }

    private async Task SetLevelAsync(int level)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "DECLARE @s nvarchar(200) = CONCAT(N'ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = ', {0}); EXEC (@s);", level);
    }

    private sealed class Restore(Func<Task> back) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await back();
    }

    private sealed record World(TestDocumentBuilder Builder, IReadOnlyList<TestDocument> Tables)
    {
        public TestDocument First => Tables[0];
    }

    private static Task<int> AddAsync(RowStore store, World w)
        => store.AddMissingRowsOfYearAsync(w.First.DocumentId, w.First.SheetDefId, new PeriodKey(Nov), null, 1, Now, null, default);

    /// <summary>January with rows before the approval, rows after it, and a later row of the template that is no late row.</summary>
    private async Task<World> ArrangeAsync(int tables, int rows, int late, DocumentStatus status, bool markIsKnown, bool november = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var first = await builder.BuildAsync(
            Jan, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.PerPeriodInstance);
        await builder.AddPeriodAsync(first, new PeriodKey(Nov));
        var all = new List<TestDocument> { first };
        for (var i = 1; i < tables; i++)
        {
            all.Add(await builder.AddTableAsync(first, TableLayoutKind.PerPeriodInstance, monthColumns: 0, rowCount: 1));
        }

        var w = new World(builder, all);
        if (november)
        {
            await using var opened = builder.CreateContext();
            foreach (var table in all)
            {
                await opened.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                    VALUES ({Nov}, NEXT VALUE FOR doc.TableInstanceSeq, {table.DocumentId}, {table.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME());
                    """);
            }
        }

        await AddRowsAsync(w, "ROW", rows);
        if (status != DocumentStatus.Draft)
        {
            await using var db = builder.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var state = new ApprovalState(first.DocumentId, first.SheetDefId, Jan);
            state.Submit(1, Now);
            if (status == DocumentStatus.Approved)
            {
                state.Approve(1, Now);
            }

            if (markIsKnown && status == DocumentStatus.Approved)
            {
                var content = await new ApprovedContentStore(db).CaptureAsync(first.SheetDefId, default);
                state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            }

            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await AddRowsAsync(w, "LATE", late);
        await using (var db = builder.CreateContext())
        {
            foreach (var table in all)
            {
                var def = new RowDef(
                    table.TableDefId, RowKey.Create("OFTEMPLATE"), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "Row" }), RowKind.Item);
                db.RowDefs.Add(def);
                await db.SaveChangesAsync();
                var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, default);
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), id, table.TableInstanceId, RowKey.Create("OFTEMPLATE"), 1, Now, def.Id));
                await db.SaveChangesAsync();
            }
        }

        return w;
    }

    private async Task AddRowsAsync(World w, string name, int count)
    {
        if (count == 0)
        {
            return;
        }

        await using var db = w.Builder.CreateContext();
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", count * w.Tables.Count, default);
        foreach (var table in w.Tables)
        {
            for (var i = 0; i < count; i++)
            {
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), id++, table.TableInstanceId, RowKey.Create($"{name}{i}"), i + 1, Now));
            }
        }

        await db.SaveChangesAsync();
    }

    private static async Task SetVersionAsync(World w, WorkflowMode workflow, TemplateLayout layout)
    {
        await using var db = w.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)workflow}, Layout = {(byte)layout} WHERE Id = {w.First.TemplateVersionId}");
    }

    private static async Task<(long? Mark, List<TableRow> Rows)> RowsAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var instances = w.Tables.Select(t => t.TableInstanceId).ToList();
        return (
            await db.ApprovalStates.Where(a => a.DocumentId == w.First.DocumentId).Select(a => a.ApprovedRowMark).SingleOrDefaultAsync(),
            await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == Jan && instances.Contains(r.TableInstanceId)).ToListAsync());
    }

    private async Task<List<long>> LateAsync(World w, LateRowsOf view, bool allVersions = true)
    {
        await using var db = w.Builder.CreateContext();
        return [.. (await Store(db, w, allVersions).GetLateRowIdsAsync(
            [.. w.Tables.Select(t => t.TableInstanceId)], new PeriodKey(Jan), view, default)).Order()];
    }

    /// <summary>The rows of a month that <c>rpt.fn_LateRow</c> calls late by the approval of January, also asked as for a sheet copy.</summary>
    private static async Task<List<long>> LateInReportsAsync(World w, long? copyId, int period)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Database.SqlQuery<long>($"""
            SELECT r.Id AS Value
            FROM   doc.TableInstance ti
            JOIN   doc.Document d        ON d.Id = ti.DocumentId
            JOIN   cfg.TableDef td       ON td.Id = ti.TableDefId
            JOIN   cfg.SheetDef sd       ON sd.Id = td.SheetDefId
            JOIN   cfg.TemplateVersion v ON v.Id = sd.TemplateVersionId
            JOIN   doc.TableRow r        ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
            LEFT JOIN wf.ApprovalState a ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = {Jan} AND a.SheetCopyId IS NULL
            CROSS APPLY rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, v.Layout, v.WorkflowMode, {copyId}, d.ProjectId, ti.PeriodKey, ti.Id) AS late
            WHERE  ti.PeriodKey = {period} AND ti.DocumentId = {w.First.DocumentId}
            ORDER BY r.Id
            """).ToListAsync();
    }

    private RowStore Store(EcrDbContext db, World w, bool allVersions = true)
    {
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearSheet(w.First.SheetDefId).Returns(true);
        registry.IsYearVersion(w.First.TemplateVersionId).Returns(true);
        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = allVersions ? "true" : "false" })
            .Build();
        return new RowStore(
            db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now), monthRouter: new MonthColumnRouter(db, settings, registry));
    }

    /// <summary>Logical reads per table of the statement that finds the late rows: the statement the store sends, sent again.</summary>
    private async Task<Dictionary<string, long>> TableReadsAsync(World w)
    {
        var sent = new List<(string Text, List<SqlParameter> Parameters)>();
        using (new SqlClientCommandCounter(new CommandTally(), c =>
        {
            if (Measuring.Value is { Value: true })
            {
                sent.Add((c.CommandText, [.. c.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return true;
        }))
        {
            Measuring.Value = new StrongBox<bool>(true);
            try
            {
                await LateAsync(w, LateRowsOf.Month);
            }
            finally
            {
                Measuring.Value = null;
            }
        }

        var (text, parameters) = Assert.Single(sent);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text};\nSET STATISTICS IO OFF;";
        command.Parameters.AddRange([.. parameters]);

        // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
        await command.ExecuteNonQueryAsync();
        return messages
            .SelectMany(m => Regex.Matches(m, @"Table '(\w+)'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5)))
            .GroupBy(m => m.Groups[1].Value)
            .ToDictionary(g => g.Key, g => g.Sum(m => long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
    }

    /// <summary>The levels of the deepest index of <c>doc.TableRow</c>, over all partitions.</summary>
    private async Task<int> RowDepthAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @id int = OBJECT_ID(N'doc.TableRow');
            SELECT CAST(MAX(index_depth) AS int) FROM sys.dm_db_index_physical_stats(DB_ID(), @id, NULL, NULL, 'LIMITED');
            """;
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Logical reads of the session, with what the session itself costs in between.</summary>
    private async Task<long> ReadsAsync(World w, Func<RowStore, Task> action)
    {
        await using var db = w.Builder.CreateContext();
        await db.Database.OpenConnectionAsync();
        var store = Store(db, w);
        var before = await SessionReadsAsync(db);
        await action(store);
        return await SessionReadsAsync(db) - before;
    }

    private static async Task<long> SessionReadsAsync(EcrDbContext db)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<CommandTallySnapshot> MeasureAsync(Func<Task> action)
    {
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
        counter.Tally.Reset();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await action();
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        return counter.Tally.Snapshot();
    }
}
