using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The first calculation of a document inserts cells, and an insert asks for its row (foreign key). Every writer takes its rows
/// (period, id) before its first cell; otherwise an edit, which holds the rows and asks for the cells, closes a cycle (error 1205).
/// </summary>
/// <remarks>
/// The order is asked from the server: a second connection holds one row, waits until the writer stands behind it, and then looks
/// whether the writer already holds what comes later in the order. No timing decides the result.
/// </remarks>
[Collection("SqlServer")]
public sealed class FirstCalculationLockOrderTests(SqlServerFixture sql) : IAsyncLifetime
{
    /// <summary>Documents of tens of thousands of cells: their cells are removed at the end of the test.</summary>
    private readonly List<long> _large = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => SharedDataCleanup.DeleteCellsAsync(sql.ConnectionString, _large);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_calculated_write_of_new_cells_waits_for_a_row_without_holding_a_cell()
    {
        var fx = await BuildAsync();
        await using var other = await HoldRowAsync(fx.P1, fx.P1.RowIds[^1]);

        await using var db = fx.Builder.CreateContext();
        var write = new NormalizedCellStore(db).ApplyBatchAsync([fx.Calculated(fx.P1, 1, 5m)], CancellationToken.None);
        await WaitForAWaiterAsync(other, write);

        var free = await IsFreeAsync(
            other,
            $"SELECT 1 FROM doc.CellValue WITH (UPDLOCK, HOLDLOCK) WHERE PeriodKey = {Text(fx.P1.PeriodKey.Value)} AND TableRowId = {Text(fx.P1.RowIds[0])}");
        await ExecuteAsync(other, "ROLLBACK");
        await write;

        Assert.True(free, "The write holds cells while it waits for a row.");
        Assert.All(await fx.NumbersAsync(fx.P1, 1), v => Assert.Equal(5m, v));
    }

    /// <summary>An edit that claims rows of the month it shows and touches rows of an earlier month: the earlier row first.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_edit_of_two_months_takes_the_rows_of_both_in_one_order()
    {
        var fx = await BuildAsync();
        var claimed = await fx.VersionsAsync(fx.P2);
        await using var other = await HoldRowAsync(fx.P1, fx.P1.RowIds[0]);

        await using var db = fx.Builder.CreateContext();
        var write = new NormalizedCellStore(db).ApplyBatchAsync(
            [fx.Edited(fx.P2, 0, 7m) with { ExpectedRowVersions = claimed }, fx.Edited(fx.P1, 0, 7m)], CancellationToken.None);
        await WaitForAWaiterAsync(other, write);

        var free = await IsFreeAsync(
            other,
            $"SELECT 1 FROM doc.TableRow WITH (UPDLOCK, HOLDLOCK) WHERE PeriodKey = {Text(fx.P2.PeriodKey.Value)} AND Id = {Text(fx.P2.RowIds[0])}");
        await ExecuteAsync(other, "ROLLBACK");
        await write;

        Assert.True(free, "The edit holds a row of the later month while it waits for a row of the earlier one.");
        Assert.All(await fx.NumbersAsync(fx.P2, 0), v => Assert.Equal(7m, v));
    }

    /// <summary>Two writes in one transaction: the first one also takes the rows named for the second, before any cell.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_transaction_with_two_writes_takes_the_rows_of_both_before_the_first_cell(bool edit)
    {
        var fx = await BuildAsync();
        await using var other = await HoldRowAsync(fx.P2, fx.P2.RowIds[0]);

        await using var db = fx.Builder.CreateContext();
        var write = Task.Run(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var store = new NormalizedCellStore(db);
            store.PlanRows([.. Rows(fx.P1), .. Rows(fx.P2)], edit);
            foreach (var instance in new[] { fx.P1, fx.P2 })
            {
                await store.ApplyBatchAsync([edit ? fx.Edited(instance, 0, 3m) : fx.Calculated(instance, 0, 3m)], CancellationToken.None);
            }

            await transaction.CommitAsync();
        });
        await WaitForAWaiterAsync(other, write);

        var free = await IsFreeAsync(
            other,
            $"SELECT 1 FROM doc.CellValue WITH (UPDLOCK, HOLDLOCK) WHERE PeriodKey = {Text(fx.P1.PeriodKey.Value)} AND TableRowId = {Text(fx.P1.RowIds[0])}");
        await ExecuteAsync(other, "ROLLBACK");
        await write;

        Assert.True(free, "The first write holds cells while the transaction still waits for a row of the second.");
        Assert.All(await fx.NumbersAsync(fx.P2, 0), v => Assert.Equal(3m, v));

        static IEnumerable<(int, long)> Rows(TestPeriodInstance instance) => instance.RowIds.Select(r => (instance.PeriodKey.Value, r));
    }

    /// <summary>The rows travel with the first write command: no command of their own, whatever the number of tables.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Holding_the_rows_costs_no_command(int instances)
    {
        var fx = await BuildAsync();
        TestPeriodInstance[] all = [fx.P1, fx.P2, fx.P3];
        await using var db = fx.Builder.CreateContext();
        var store = new NormalizedCellStore(db);
        await db.Database.OpenConnectionAsync();

        using var counter = new SqlClientCommandCounter();
        counter.Tally.Reset();
        await store.ApplyBatchAsync([.. all.Take(instances).Select(p => fx.Calculated(p, 1, 5m))], CancellationToken.None);
        counter.AssertObserved();
        var calculated = counter.Tally.Snapshot();
        Assert.True(calculated["MERGE doc.CellValue"] == 1 && calculated.Total == 1 + instances, calculated.Format()); // + an instance per month
        Assert.Equal(instances * fx.P1.RowIds.Count, store.LastUpsertRowsAffected);

        var claimed = await fx.VersionsAsync(fx.P2);
        counter.Tally.Reset();
        await store.ApplyBatchAsync(
            [fx.Edited(fx.P2, 0, 7m) with { ExpectedRowVersions = claimed }, fx.Edited(fx.P1, 0, 7m)], CancellationToken.None);
        var edited = counter.Tally.Snapshot();
        Assert.True(edited.Total == 3 && edited["MERGE doc.CellValue"] == 1, edited.Format()); // claim, touch, cells
    }

    /// <summary>
    /// A write asks only for its own rows and cells, however large it is: an edit of another document in the same month (a row held, a
    /// cell held) does not stop it. A plan that reads the month's rows or cells as a whole would, and it would lock them in its own order.
    /// </summary>
    /// <param name="newMonth">
    /// The statistics are older than the month: they say that it is empty, as they do before the first calculation of a new month.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_large_calculated_write_does_not_wait_for_a_row_or_a_cell_of_another_document(bool newMonth)
    {
        const int columns = 13; // 78,000 cells: 20 commands, the statistics are refreshed between them
        var month = newMonth ? 202611 : 202601;
        await StatisticsAsync(newMonth ? "WITH FULLSCAN, NORECOMPUTE" : "WITH FULLSCAN");
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var stranger = await builder.BuildAsync(periodKey: month, columnCount: 1, rowCount: 4, ct: CancellationToken.None);
        await using (var db = builder.CreateContext())
        {
            await new NormalizedCellStore(db).ApplyAsync(
                new CellChangeSet(
                    stranger.TableInstanceId,
                    [new CellRecord(
                        new CellAddress(stranger.PeriodKey, stranger.RowIds[0], stranger.ColumnDefIds[0]), stranger.TableDefId,
                        new CellValueData { ValueNumeric = 1m })],
                    [], [], 1, false),
                CancellationToken.None);
        }

        var doc = await builder.BuildAsync(periodKey: month, columnCount: columns, rowCount: 6500, ct: CancellationToken.None);
        _large.Add(doc.DocumentId);
        CellRecord Cell(long row, int column) => new(
            new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[column]), doc.TableDefId,
            new CellValueData { ValueNumeric = row + column, IsCalculated = column > 0 });
        await using (var db = builder.CreateContext())
        {
            await new NormalizedCellStore(db).ApplyAsync(
                new CellChangeSet(doc.TableInstanceId, [.. doc.RowIds.Select(r => Cell(r, 0))], [], [], 1, false), CancellationToken.None);
        }

        await using var other = await HoldRowAsync(new TestPeriodInstance(stranger.PeriodKey, stranger.TableInstanceId, stranger.RowIds, []), stranger.RowIds[0]);
        await ExecuteAsync(
            other, $"UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE PeriodKey = {Text(month)} AND TableRowId = {Text(stranger.RowIds[0])}");

        await using var context = builder.CreateContext();
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 3000");
        var error = await Record.ExceptionAsync(() => new NormalizedCellStore(context).ApplyAsync(
            new CellChangeSet(
                doc.TableInstanceId, [.. doc.RowIds.SelectMany(r => Enumerable.Range(1, columns - 1).Select(c => Cell(r, c)))], [], [], 1, false)
            {
                TouchesInstance = true,
            },
            CancellationToken.None));
        var plans = await PlansOfTheCellWriteAsync();
        await ExecuteAsync(other, "ROLLBACK");
        var left = await RemoveCellsAsync(month, doc.TableInstanceId);
        await StatisticsAsync("WITH FULLSCAN");

        Assert.True(error is null, $"{error?.Message}\nPlans: {plans}");
        Assert.Contains("Seek", plans, StringComparison.Ordinal);
        Assert.DoesNotContain("Scan", plans, StringComparison.Ordinal);
        Assert.DoesNotContain("Hash Match", plans, StringComparison.Ordinal);
        Assert.Equal(0, left);
    }

    /// <summary>The database is shared by the whole pass and its size is checked at the end: a document of this size does not stay.</summary>
    /// <returns>How many cells of the document are left.</returns>
    private async Task<int> RemoveCellsAsync(int month, long tableInstanceId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            DECLARE @removed int = 1;
            WHILE @removed > 0
            BEGIN
                DELETE TOP (4000) c
                  FROM doc.CellValue AS c
                 WHERE c.PeriodKey = @month
                   AND EXISTS (SELECT 1 FROM doc.TableRow AS r
                                WHERE r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.TableInstanceId = @instance);
                SET @removed = @@ROWCOUNT;
            END;
            SELECT COUNT(*) FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
             WHERE c.PeriodKey = @month AND r.TableInstanceId = @instance;
            """;
        command.Parameters.AddWithValue("@month", month);
        command.Parameters.AddWithValue("@instance", tableInstanceId);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Statistics of the rows and the cells; the plans made before are dropped.</summary>
    private async Task StatisticsAsync(string options)
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(
            connection,
            $"UPDATE STATISTICS doc.TableRow {options}; UPDATE STATISTICS doc.CellValue {options}; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");
    }

    /// <summary>How the plans of the cell write reach the rows and the cells, for the message of a failure.</summary>
    private async Task<string> PlansOfTheCellWriteAsync()
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var plan in await PlanCache.PlansAsync(sql.ConnectionString, "MERGE doc.CellValue"))
        {
            foreach (var step in XDocument.Parse(plan).Descendants().Where(e => e.Name.LocalName == "RelOp"))
            {
                var how = (string?)step.Attribute("PhysicalOp");
                var read = step.Elements().Elements().FirstOrDefault(e => e.Name.LocalName == "Object");
                if (how is "Hash Match" or "Merge Join" or "Parallelism" || (string?)read?.Attribute("Table") is "[TableRow]" or "[CellValue]")
                {
                    found.Add($"{how} {(string?)read?.Attribute("Index")}");
                }
            }
        }

        return found.Count == 0 ? "none in the cache" : string.Join(" | ", found);
    }

    /// <summary>
    /// A person's edit, a formula write and a cascade meet on rows whose cells do not exist yet, 20 times. No command loses a deadlock,
    /// each address has one cell, and the last number of every writer is there.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_edit_and_two_first_calculations_of_the_same_rows_do_not_deadlock()
    {
        const int rounds = 20;
        const int batches = 3;
        var fx = await BuildAsync();
        TestPeriodInstance[] forward = [fx.P1, fx.P2, fx.P3];
        TestPeriodInstance[] backward = [fx.P3, fx.P2, fx.P1];
        var victims = new List<string>();

        for (var round = 0; round < rounds; round++)
        {
            await using (var connection = await OpenAsync())
            {
                foreach (var p in forward)
                {
                    await ExecuteAsync(
                        connection,
                        $"DELETE doc.CellValue WHERE PeriodKey = {Text(p.PeriodKey.Value)} AND TableRowId IN ({string.Join(',', p.RowIds)})");
                }
            }

            using var together = new Barrier(3);
            var at = round;
            await Task.WhenAll(
                WriterAsync(together, i => [.. forward.Select(p => fx.Edited(p, 0, At(at, i)))], at),
                WriterAsync(together, i => [.. forward.Select(p => fx.Calculated(p, 1, At(at, i)))], at),
                WriterAsync(together, i => [.. backward.Select(p => fx.Calculated(p, 2, At(at, i)))], at));

            foreach (var p in forward)
            {
                for (var column = 0; column < 3; column++)
                {
                    if (victims.Count == 0)
                    {
                        var numbers = await fx.NumbersAsync(p, column);
                        Assert.Equal(p.RowIds.Count, numbers.Count);
                        Assert.All(numbers, v => Assert.Equal(At(at, batches - 1), v));
                    }
                }
            }
        }

        Assert.True(victims.Count == 0, $"Deadlocks: {victims.Count} ({string.Join("; ", victims)}).");

        static decimal At(int round, int batch) => (round * batches) + batch;

        Task WriterAsync(Barrier together, Func<int, CellChangeSet[]> sets, int round) => Task.Factory.StartNew(
            async () =>
            {
                await using var db = fx.Builder.CreateContext();
                var store = new NormalizedCellStore(db);
                await db.Database.OpenConnectionAsync();
                together.SignalAndWait(TimeSpan.FromSeconds(30));
                for (var i = 0; i < batches; i++)
                {
                    try
                    {
                        await store.ApplyBatchAsync(sets(i), CancellationToken.None);
                    }
                    catch (SqlException ex) when (ex.Number == 1205)
                    {
                        lock (victims)
                        {
                            victims.Add($"round {Text(round)} batch {Text(i)}");
                        }
                    }
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A second connection with an open transaction that holds one row as an edit does.</summary>
    private async Task<SqlConnection> HoldRowAsync(TestPeriodInstance instance, long rowId)
    {
        var connection = await OpenAsync();
        await ExecuteAsync(
            connection,
            $"SET LOCK_TIMEOUT 0; BEGIN TRANSACTION; UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE PeriodKey = {Text(instance.PeriodKey.Value)} AND Id = {Text(rowId)}");
        return connection;
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task WaitForAWaiterAsync(SqlConnection holder, Task write)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(12);
        while (true)
        {
            await using var command = holder.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID";
            if ((int)(await command.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            if (write.IsCompleted)
            {
                await write;
                Assert.Fail("The write did not ask for the held row.");
            }

            Assert.True(DateTime.UtcNow < until, "No write came to wait for the held row.");
            await Task.Delay(50);
        }
    }

    /// <summary>Whether the locks of the query are granted at once (<c>LOCK_TIMEOUT 0</c>, error 1222 otherwise).</summary>
    private static async Task<bool> IsFreeAsync(SqlConnection connection, string query)
    {
        try
        {
            await ExecuteAsync(connection, query);
            return true;
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            return false;
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Fixture> BuildAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 3, rowCount: 4, ct: CancellationToken.None);
        var p2 = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202602), CancellationToken.None);
        var p3 = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603), CancellationToken.None);
        return new Fixture(builder, doc, new TestPeriodInstance(doc.PeriodKey, doc.TableInstanceId, doc.RowIds, []), p2, p3);
    }

    private sealed record Fixture(
        TestDocumentBuilder Builder, TestDocument Doc, TestPeriodInstance P1, TestPeriodInstance P2, TestPeriodInstance P3)
    {
        /// <summary>As the recalculation writes: the rows keep their versions, the instance gets a new one.</summary>
        public CellChangeSet Calculated(TestPeriodInstance instance, int column, decimal value)
            => new(instance.TableInstanceId, Cells(instance, column, value, true), [], [], ChangedByUserId: 1, IsLateEdit: false)
            {
                TouchesInstance = true,
            };

        /// <summary>As a person's edit writes: every row is touched.</summary>
        public CellChangeSet Edited(TestPeriodInstance instance, int column, decimal value)
            => new(instance.TableInstanceId, Cells(instance, column, value, false), [], [.. instance.RowIds], ChangedByUserId: 1, IsLateEdit: false);

        public async Task<List<decimal?>> NumbersAsync(TestPeriodInstance instance, int column)
        {
            await using var db = Builder.CreateContext();
            var columnId = Doc.ColumnDefIds[column];
            return await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == instance.PeriodKey.Value && instance.RowIds.Contains(c.TableRowId) && c.ColumnDefId == columnId)
                .Select(c => c.ValueNumeric)
                .ToListAsync();
        }

        public async Task<Dictionary<long, string>> VersionsAsync(TestPeriodInstance instance)
        {
            await using var db = Builder.CreateContext();
            return await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == instance.PeriodKey.Value && instance.RowIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => Convert.ToBase64String(r.RowVersion));
        }

        private List<CellRecord> Cells(TestPeriodInstance instance, int column, decimal value, bool calculated)
            => [.. instance.RowIds.Select(r => new CellRecord(
                new CellAddress(instance.PeriodKey, r, Doc.ColumnDefIds[column]),
                Doc.TableDefId,
                new CellValueData { ValueNumeric = value, IsCalculated = calculated }))];
    }
}
