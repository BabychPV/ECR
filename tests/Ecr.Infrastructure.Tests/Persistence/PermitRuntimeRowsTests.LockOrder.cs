// tests/Ecr.Infrastructure.Tests/Persistence/PermitRuntimeRowsTests.LockOrder.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-permit-refresh-cells-before-rows: a refresh writes the cells of new rows first and touches existing rows afterwards. An edit that
/// holds an existing row and asks for a cell behind the new ones would close a cycle, if the two could meet at all.
/// </summary>
public sealed partial class PermitRuntimeRowsTests
{
    /// <summary>
    /// The refresh stands between its two writes; an edit of an existing row and of a row with a higher id comes then.
    /// </summary>
    /// <param name="sheetLock">
    /// <c>true</c> - as every writer of the product: the edit takes the shared lock of the sheet first, and the refresh holds the exclusive
    /// one. <c>false</c> - the control: without that lock the same steps do end in error 1205, so the test can see the cycle.
    /// </param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_refresh_that_adds_and_updates_rows_does_not_deadlock_with_an_edit(bool sheetLock)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        var rows = await scene.RowsAsync();
        var instanceId = await scene.InstanceIdAsync();
        var doc = scene.Sheet.Doc;
        var (limitColumn, factColumn) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);

        // The permit has a row the document does not have yet, and another limit for a row it has: the refresh does both writes.
        await scene.ExecuteAsync(
            $"DELETE FROM doc.CellValue WHERE PeriodKey = {January.Value} AND TableRowId = {rows[2].Id}; "
            + $"DELETE FROM doc.TableRow WHERE PeriodKey = {January.Value} AND Id = {rows[2].Id}");
        await SetPermitLimitAsync(scene, scene.Permit.RowEntryIds[0], 99m);

        long laterRow = 0;
        Task<Exception?>? edit = null;
        var between = new BeforeCommand(
            text => text.Contains("aud.CellChange", StringComparison.Ordinal) && text.Contains("ROW_NUMBER()", StringComparison.Ordinal),
            async () =>
            {
                laterRow = await AddLaterRowAsync();
                edit = Task.Run(() => Record.ExceptionAsync(EditAsync));
                await WaitUntilWaitingAsync(edit);
            });
        await using var refreshDb = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .AddInterceptors(between)
            .Options);

        Ecr.Application.Permits.Bindings.PermitRefreshResultDto? result = null;
        var refreshError = await Record.ExceptionAsync(async () =>
            result = await NewHandler(refreshDb, Jobs()).HandleAsync(scene.DocumentId, $"B{_tag}", January.Value, profile, default));

        Assert.NotNull(edit); // the refresh did stand between its writes
        var editError = await edit;
        if (!sheetLock)
        {
            Assert.True(IsDeadlock(editError) || IsDeadlock(refreshError), $"refresh: {refreshError?.Message}; edit: {editError?.Message}");
            return;
        }

        Assert.True(refreshError is null && editError is null, $"refresh: {refreshError}; edit: {editError}");
        Assert.Equal((1, 1), (result!.Added, result.Updated));
        var first = await scene.CellsAsync(rows[0].Id);
        Assert.Equal((99m, 5m), (first[limitColumn].Number, first[factColumn].Number));
        Assert.Equal(5m, (await scene.CellsAsync(laterRow))[factColumn].Number);

        // Harsher than the product, where adding a row to this sheet waits for the refresh as well: the row is simply there.
        async Task<long> AddLaterRowAsync()
        {
            var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, default);
            await using var db = scene.NewContext();
            db.TableRows.Add(new Ecr.Domain.Entities.Documents.TableRow(January, id, instanceId, RowKey.Create($"LATER{_tag}"), 99, Now));
            await db.SaveChangesAsync();
            return id;
        }

        // As PatchCellsHandler: the lock of the sheet, the rows, the cells, one transaction.
        async Task EditAsync()
        {
            await using var db = scene.NewContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW"); // the control always loses the same side
            if (sheetLock)
            {
                await new SheetEditGate(db).EnterEditAsync(scene.DocumentId, doc.SheetDefId, January, default);
            }

            CellRecord Cell(long row) => new(new CellAddress(January, row, factColumn), doc.TableDefId, new CellValueData { ValueNumeric = 5m });
            await new NormalizedCellStore(db).ApplyAsync(
                new CellChangeSet(instanceId, [Cell(rows[0].Id), Cell(laterRow)], [], [rows[0].Id, laterRow], 1, false), default);
            await transaction.CommitAsync();
        }

        async Task WaitUntilWaitingAsync(Task writer)
        {
            await using var watch = new SqlConnection(sql.ConnectionString);
            await watch.OpenAsync();
            for (var i = 0; i < 200 && !writer.IsCompleted; i++)
            {
                await using var command = watch.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID()";
                if ((int)(await command.ExecuteScalarAsync())! > 0)
                {
                    return;
                }

                await Task.Delay(50);
            }
        }

        static bool IsDeadlock(Exception? error)
        {
            for (var e = error; e is not null; e = e.InnerException)
            {
                if (e is SqlException { Number: 1205 })
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Runs an action once, before the first command whose text matches.</summary>
    private sealed class BeforeCommand(Func<string, bool> matches, Func<Task> action) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.Exchange(ref _done, 1) == 0)
            {
                await action().ConfigureAwait(false);
            }

            return result;
        }
    }
}
