// tests/Ecr.Infrastructure.Tests/Persistence/PlanForSmallTablesTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A plan is kept for a long time, and it may be made while the server takes the tables for almost empty: in a new installation, or in a new month
/// that the statistics do not know yet. What is read for one document has to be found by that document then too.
/// </summary>
/// <remarks>Mutation: drop a <c>FORCESEEK</c> from the reading - the rows or the approvals of all documents are read.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-plan-for-small-tables")]
public sealed class PlanForSmallTablesTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Period = 202611;
    private const int RowsOfOthers = 20_000;
    private const int CellsOfOthers = 2_000;
    private const int ApprovalsOfOthers = 2_000;

    /// <summary>The cells of a table: its rows are found by the table, not among all rows of the month, and its cells by the rows.</summary>
    /// <remarks>
    /// Rows, not pages: the reading of tables whose month is not named scans <c>doc.TableInstance</c> on purpose, and its pages are those of all documents
    /// that the other tests of this database have made. They are no part of the question here.
    /// </remarks>
    [Fact]
    public async Task The_cells_of_a_table_do_not_read_the_rows_of_other_documents()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Period);
        var other = await builder.BuildAsync(Period);
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var store = new NormalizedCellStore(db);
        await store.ApplyAsync(
            new CellChangeSet(
                doc.TableInstanceId,
                [new CellRecord(new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = 5m })],
                [], doc.RowIds, ChangedByUserId: 1, IsLateEdit: false),
            CancellationToken.None);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT TOP ({RowsOfOthers}) {Period}, -ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), {other.TableInstanceId},
                   CONCAT(N'X', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 1, SYSUTCDATETIME()
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            SELECT PeriodKey, Id, {other.ColumnDefIds[1]}, {other.TableDefId}, 1
              FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {other.TableInstanceId} AND Id < 0 AND Id >= -{CellsOfOthers};
            """);
        string[] tables = ["doc.TableRow", "doc.TableInstance", "doc.CellValue"];
        try
        {
            await db.Database.OpenConnectionAsync();
            await RealStatisticsAsync(db, tables);
            await ReadAsync("the real tables");
            await SmallStatisticsAsync(db, tables);
            await ReadAsync("almost empty tables");
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM doc.CellValue WHERE PeriodKey = {Period} AND TableRowId < 0 AND TableDefId = {other.TableDefId};
                DELETE FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {other.TableInstanceId} AND Id < 0;
                """);
            await KnownAgainAsync(db, tables);
        }

        async Task ReadAsync(string plan)
        {
            recorder.Commands.Clear();
            recorder.IsOn = true;
            Assert.Single(await store.ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None));
            Assert.Single(await store.ReadSlicesAsync([doc.TableInstanceId], doc.PeriodKey, CancellationToken.None));
            Assert.Single(await store.ReadSlicesAsync([doc.TableInstanceId], CancellationToken.None));
            recorder.IsOn = false;
            var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), transaction: null, recorder);
            var shown = $"plan for {plan}:\n{string.Join('\n', steps)}";
            output.WriteLine(shown);

            // Three readings, each of the rows of this table and of the one cell.
            Assert.True(RowsOf("TableRow") is >= 3 and var rows && rows <= 3 * doc.RowIds.Count, shown);
            Assert.True(RowsOf("CellValue") is >= 3 and <= 6, shown);

            // The two readings that name the month find the table itself, too.
            var byKey = steps.Where(s => s is { Table: "TableInstance", SoughtBy: "Id, PeriodKey" }).ToList();
            Assert.True(byKey.Count >= 2 && byKey.Sum(s => s.Rows) == 2, shown);

            long RowsOf(string table) => steps.Where(s => s.Table == table).Sum(s => s.Rows);
        }
    }

    /// <summary>
    /// The states of the sheets a calculation or an edit enters, read while their locks are held: found by the document. The version of the month is
    /// worked out for each state, so for the states of all documents it cost hundreds of thousands of pages.
    /// </summary>
    [Fact]
    public async Task Entering_the_sheets_of_a_document_does_not_read_the_approvals_of_others()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Period);
        var other = await builder.BuildAsync(Period);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({doc.DocumentId}, {doc.SheetDefId}, {Period}, {(byte)DocumentStatus.Approved}, SYSUTCDATETIME());
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            SELECT TOP ({ApprovalsOfOthers}) {other.DocumentId}, {other.SheetDefId}, 300000 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
                   {(byte)DocumentStatus.Approved}, SYSUTCDATETIME()
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            """);
        List<SheetPeriod> sheets = [.. new[] { Period - 1, Period, Period + 1 }.Select(p => new SheetPeriod(doc.SheetDefId, null, p))];
        try
        {
            await CompareAsync(
                db, ["wf.ApprovalState", "cfg.TemplateVersion"], most: 100,
                async () =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    var states = await new SheetEditGate(db).EnterSheetsAsync(doc.DocumentId, sheets, CancellationToken.None);
                    Assert.Equal([DocumentStatus.Draft, DocumentStatus.Approved, DocumentStatus.Draft], states);
                    await transaction.RollbackAsync();
                });
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {other.DocumentId} AND PeriodKey > 300000");
            await KnownAgainAsync(db, "wf.ApprovalState", "cfg.TemplateVersion");
        }
    }

    /// <summary>The same reading with a plan for the real tables and with one for almost empty ones.</summary>
    /// <param name="db">Context whose session reads.</param>
    /// <param name="tables">Tables the server is told to be small.</param>
    /// <param name="most">Pages the second plan may read more.</param>
    /// <param name="read">The reading, with the check of its answer.</param>
    private async Task CompareAsync(EcrDbContext db, string[] tables, long most, Func<Task> read)
    {
        await db.Database.OpenConnectionAsync();
        await RealStatisticsAsync(db, tables);
        var known = await LeastAsync(db, read);
        await SmallStatisticsAsync(db, tables);
        var small = await LeastAsync(db, read);
        output.WriteLine($"pages with a plan for the real tables / for almost empty ones: {known}/{small}");
        Assert.True(small <= known + most, $"{known}/{small}");
    }

    /// <summary>Pages of one reading, without those of making the plan.</summary>
    private static async Task<long> LeastAsync(EcrDbContext db, Func<Task> read)
        => (await PagesOf.SmallestAsync(db, async () =>
        {
            await read();
            return true;
        })).Pages;

    private static async Task RealStatisticsAsync(EcrDbContext db, string[] tables)
    {
        foreach (var table in tables)
        {
            await ExecuteAsync(db, $"UPDATE STATISTICS {table} WITH FULLSCAN; EXEC sys.sp_recompile N'{table}';");
        }
    }

    private static async Task SmallStatisticsAsync(EcrDbContext db, string[] tables)
    {
        foreach (var table in tables)
        {
            await ExecuteAsync(db, $"UPDATE STATISTICS {table} WITH ROWCOUNT = 2, PAGECOUNT = 1; EXEC sys.sp_recompile N'{table}';");
        }
    }

    /// <summary>The real count of rows and pages back, for the other tests of the database.</summary>
    private static async Task KnownAgainAsync(EcrDbContext db, params string[] tables)
    {
        foreach (var table in tables)
        {
            await ExecuteAsync(db, $"DBCC UPDATEUSAGE (0, '{table}') WITH COUNT_ROWS, NO_INFOMSGS; EXEC sys.sp_recompile N'{table}';");
        }
    }

    private static async Task ExecuteAsync(EcrDbContext db, string text)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}
