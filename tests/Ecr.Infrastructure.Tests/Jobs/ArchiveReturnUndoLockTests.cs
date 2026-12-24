// tests/Ecr.Infrastructure.Tests/Jobs/ArchiveReturnUndoLockTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-archive-return-undo-cells-before-rows: when a return from the archive fails, <c>arc.usp_RestoreYear</c> removes the partial copy:
/// cells first, then rows. All other writers take the rows first. Nobody may be able to meet it half way.
/// </summary>
[Collection("SqlServer")]
public sealed class ArchiveReturnUndoLockTests(SqlServerFixture sql)
{
    private const int Period = 202710;
    private const string CopyFails = "undo-test-copy";
    private const string CellsRemoved = "undo-test-cells";

    /// <summary>
    /// The undo stands between the cells and the rows. The document that is being returned is refused to every writer (its project is
    /// archived). An active project of the same month can be edited: its edit does not wait for the undo, nor the undo for it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_undo_of_a_failed_return_does_not_meet_another_writer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var returned = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        await ExecuteAsync($"UPDATE doc.Project SET Status = 3, ClosedAt = '2020-01-01' WHERE Id = {returned.ProjectId}");
        await CellAsync(returned, 0, 1, 77);
        await CellAsync(returned, 1, 2, 88);
        await ExecuteAsync(
            $"UPDATE doc.Project SET Status = 4 WHERE Id IN (SELECT ProjectId FROM doc.Period WHERE PeriodKey = {Period}); "
            + $"EXEC arc.usp_ArchiveYear @ProjectId = {returned.ProjectId}, @FromPeriodKey = {Period}, @ToPeriodKey = {Period}");

        // Made after the archiving: an active project that shares the month would have stopped it.
        var active = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        await ExecuteAsync($"UPDATE doc.Project SET Status = 1 WHERE Id = {active.ProjectId}");

        await using var stop = await HoldAsync(CellsRemoved);
        await ExecuteAsync($"""
            CREATE TRIGGER doc.TR_UndoTestCopy ON doc.CellValue AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {Period} AND ValueNumeric = 88)
                    THROW 50999, N'{CopyFails}', 1;
            END
            """);
        await ExecuteAsync($"""
            CREATE TRIGGER doc.TR_UndoTestCells ON doc.CellValue AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM deleted WHERE PeriodKey = {Period} AND ValueNumeric = 77)
                    EXEC sp_getapplock @Resource = N'{CellsRemoved}', @LockMode = 'Exclusive', @LockTimeout = 60000;
            END
            """);

        Exception? restoreError;
        Exception? editError;
        bool refusedMeanwhile;
        try
        {
            // One cell per batch: 77 is committed, 88 fails, the undo removes 77.
            var restore = Task.Run(() => Record.ExceptionAsync(() => RestoreAsync(returned.ProjectId, batchSize: 1)));
            await WaitForAWaiterAsync(stop, restore);

            await using (var db = builder.CreateContext())
            {
                refusedMeanwhile = await new PeriodStore(db).IsDocumentProjectArchivedOrArchivingAsync(returned.DocumentId, default);
            }

            await using var edit = builder.CreateContext();
            await edit.Database.OpenConnectionAsync();
            await edit.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000");
            await using var transaction = await edit.Database.BeginTransactionAsync();
            editError = await Record.ExceptionAsync(() => new NormalizedCellStore(edit).ApplyAsync(
                new CellChangeSet(
                    active.TableInstanceId,
                    [
                        .. active.RowIds.Select(r => new CellRecord(
                            new CellAddress(active.PeriodKey, r, active.ColumnDefIds[1]), active.TableDefId,
                            new CellValueData { ValueNumeric = 5m })),
                    ],
                    [], [.. active.RowIds], 1, false),
                CancellationToken.None));

            // The edit is still open: its rows and cells stay locked while the undo goes on to the rows.
            await ExecuteAsync(stop, $"EXEC sp_releaseapplock @Resource = N'{CellsRemoved}', @LockOwner = 'Session'");
            restoreError = await restore.WaitAsync(TimeSpan.FromSeconds(60));
            if (editError is null)
            {
                await transaction.CommitAsync();
            }
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER IF EXISTS doc.TR_UndoTestCopy; DROP TRIGGER IF EXISTS doc.TR_UndoTestCells;");
        }

        var left = await CountAsync("doc.TableInstance", $"Id = {returned.TableInstanceId}")
            + await CountAsync("doc.TableRow", $"TableInstanceId = {returned.TableInstanceId}")
            + await CountAsync("doc.CellValue", $"TableRowId IN ({string.Join(',', returned.RowIds)})");
        var edited = await CountAsync(
            "doc.CellValue", $"TableRowId IN ({string.Join(',', active.RowIds)}) AND ValueNumeric = 5");
        await CleanUpAsync(returned, active);

        Assert.True(refusedMeanwhile, "The document being returned could be written while the undo was at work.");
        Assert.True(editError is null, $"The edit of the active project waited for the undo: {editError?.Message}");
        Assert.Contains(CopyFails, restoreError?.Message, StringComparison.Ordinal);
        Assert.Equal(0, left);
        Assert.Equal(active.RowIds.Count, edited);
    }

    /// <summary>Other tests archive this month too: no active project and no data of this test may stay in it.</summary>
    private async Task CleanUpAsync(TestDocument returned, TestDocument active)
    {
        await ExecuteAsync($"UPDATE doc.Project SET Status = 4 WHERE Id = {active.ProjectId}");
        await RestoreAsync(returned.ProjectId, batchSize: 500000);
        foreach (var doc in new[] { returned, active })
        {
            await ExecuteAsync(
                $"DELETE FROM doc.CellValue WHERE PeriodKey = {Period} AND TableRowId IN ({string.Join(',', doc.RowIds)}); "
                + $"DELETE FROM doc.TableRow WHERE PeriodKey = {Period} AND TableInstanceId = {doc.TableInstanceId}; "
                + $"DELETE FROM doc.TableInstance WHERE PeriodKey = {Period} AND Id = {doc.TableInstanceId};");
        }
    }

    private Task CellAsync(TestDocument doc, int row, int column, int value)
        => ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES "
            + $"({Period}, {doc.RowIds[row]}, {doc.ColumnDefIds[column]}, {doc.TableDefId}, {value}, 0, 0)");

    private Task RestoreAsync(int projectId, int batchSize)
        => ExecuteAsync(
            $"EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @FromPeriodKey = {Period}, @ToPeriodKey = {Period}, @BatchSize = {batchSize}");

    private async Task<SqlConnection> HoldAsync(string resource)
    {
        var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, $"EXEC sp_getapplock @Resource = N'{resource}', @LockMode = 'Exclusive', @LockOwner = 'Session'");
        return connection;
    }

    private static async Task WaitForAWaiterAsync(SqlConnection holder, Task<Exception?> work)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            await using var command = holder.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID";
            if ((int)(await command.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            Assert.False(work.IsCompleted, "The undo did not remove the cells.");
            Assert.True(DateTime.UtcNow < until, "The undo did not come to the cells in time.");
            await Task.Delay(50);
        }
    }

    private async Task<int> CountAsync(string table, string condition)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE PeriodKey = {Period.ToString(CultureInfo.InvariantCulture)} AND {condition}";
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, text);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 90;
        await command.ExecuteNonQueryAsync();
    }
}
