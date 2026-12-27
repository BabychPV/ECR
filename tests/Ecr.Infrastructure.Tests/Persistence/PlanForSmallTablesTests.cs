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
    private const int ApprovalsOfOthers = 2_000;

    /// <summary>The cells of a table: its rows are found by the table, not among all rows of the month.</summary>
    [Fact]
    public async Task The_cells_of_a_table_do_not_read_the_rows_of_other_documents()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Period);
        var other = await builder.BuildAsync(Period);
        await using var db = builder.CreateContext();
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
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
            """);
        try
        {
            await CompareAsync(
                db, ["doc.TableRow", "doc.TableInstance", "doc.CellValue"], most: 40,
                async () =>
                {
                    Assert.Single(await store.ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None));
                    Assert.Single(await store.ReadSlicesAsync([doc.TableInstanceId], doc.PeriodKey, CancellationToken.None));
                    Assert.Single(await store.ReadSlicesAsync([doc.TableInstanceId], CancellationToken.None));
                });
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {other.TableInstanceId} AND Id < 0");
            await KnownAgainAsync(db, "doc.TableRow", "doc.TableInstance", "doc.CellValue");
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
        foreach (var table in tables)
        {
            await ExecuteAsync(db, $"UPDATE STATISTICS {table} WITH FULLSCAN; EXEC sys.sp_recompile N'{table}';");
        }

        var known = await LeastAsync(db, read);
        foreach (var table in tables)
        {
            await ExecuteAsync(db, $"UPDATE STATISTICS {table} WITH ROWCOUNT = 2, PAGECOUNT = 1; EXEC sys.sp_recompile N'{table}';");
        }

        var small = await LeastAsync(db, read);
        output.WriteLine($"pages with a plan for the real tables / for almost empty ones: {known}/{small}");
        Assert.True(small <= known + most, $"{known}/{small}");
    }

    /// <summary>The least of three readings after the first, which makes the plan.</summary>
    private static async Task<long> LeastAsync(EcrDbContext db, Func<Task> read)
    {
        var least = long.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            var before = await PagesAsync(db);
            await read();
            least = i == 0 ? least : Math.Min(least, await PagesAsync(db) - before);
        }

        return least;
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

    private static async Task<long> PagesAsync(EcrDbContext db)
    {
        await using var command = ((SqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
