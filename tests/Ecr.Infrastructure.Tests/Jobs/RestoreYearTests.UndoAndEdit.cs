// tests/Ecr.Infrastructure.Tests/Jobs/RestoreYearTests.UndoAndEdit.cs
using System.Globalization;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class RestoreYearTests
{
    /// <summary>
    /// The return of a year fails and takes its partial copy back, while an edit holds a row of it. The edit takes the row first and its cells
    /// after that, as every writer does (<c>NormalizedCellStore.ApplyAsync</c>). Neither may be a victim of a deadlock, and what the edit has
    /// saved is not taken back.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H10")]
    public async Task The_undo_of_a_failed_return_and_an_edit_of_the_same_row_both_end()
    {
        // A month of its own: the failed return leaves it in the archive until the finally below.
        const int period = 208101;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await DocumentAsync(period);
        await CellAsync(doc, 0, 1, 77m);
        await CellAsync(doc, 1, 2, 88m);
        Task? restore = null;
        await ArchiveAsync(doc.ProjectId, period, period);
        try
        {
            await ExecuteAsync($"""
                CREATE TRIGGER doc.TR_RestoreFailTest ON doc.CellValue AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {period} AND ValueNumeric = 88)
                    BEGIN
                        WAITFOR DELAY '00:00:02';
                        THROW 50999, N'Artificial failure of the insert of a cell (test).', 1;
                    END;
                END
                """);
            restore = RestoreAsync(doc.ProjectId, period, period, batchSize: 1);
            Assert.True(await UntilAsync(() => CountAsync("doc.CellValue", period), 1), "The first cell of the year was not returned.");

            string? edit = null;
            try
            {
                // Two seconds until the failure and two more while the undo is at work.
                await ExecuteAsync($"""
                    SET XACT_ABORT ON;
                    BEGIN TRANSACTION;
                    UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {period} AND Id = {doc.RowIds[0]};
                    WAITFOR DELAY '00:00:04';
                    UPDATE doc.CellValue SET ValueNumeric = 78
                     WHERE PeriodKey = {period} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]};
                    COMMIT;
                    """);
            }
            catch (SqlException ex)
            {
                edit = string.Create(CultureInfo.InvariantCulture, $"{ex.Number}: {ex.Message}");
            }

            var failure = await Assert.ThrowsAsync<SqlException>(() => restore);
            var journal = await ScalarAsync<string>(
                $"SELECT TOP (1) ErrorMessage FROM itg.ArchiveRun WHERE ProjectId = {doc.ProjectId} ORDER BY Id DESC");

            Assert.True(edit is null, $"The edit failed: {edit}\nThe return: {failure.Number} {failure.Message}\nIts journal: {journal}");
            Assert.Equal(50999, failure.Number);
            Assert.DoesNotContain("deadlock", journal, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(78m, await ValueAsync(doc, 0, 1));
        }
        finally
        {
            await ReturnAfterAllAsync(doc, period, restore);
        }
    }

    /// <summary>
    /// The same undo, while a calculation writes a formula cell of the partial copy. It changes the cell and then the table, never the row, so the
    /// versions of the rows say nothing: what it saved is kept all the same.
    /// </summary>
    /// <remarks>Mutation: remove the comparison of the version of the table in the undo of <c>arc.usp_RestoreYear</c> - red, the number is gone.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H10")]
    public async Task The_undo_of_a_failed_return_keeps_what_a_calculation_has_saved_meanwhile()
    {
        const int period = 208102;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await DocumentAsync(period);
        await CellAsync(doc, 0, 1, 77m);
        await CellAsync(doc, 1, 2, 88m);
        Task? restore = null;
        await ArchiveAsync(doc.ProjectId, period, period);
        try
        {
            await ExecuteAsync($"""
                CREATE TRIGGER doc.TR_RestoreFailTest ON doc.CellValue AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {period} AND ValueNumeric = 88)
                    BEGIN
                        WAITFOR DELAY '00:00:02';
                        THROW 50999, N'Artificial failure of the insert of a cell (test).', 1;
                    END;
                END
                """);
            restore = RestoreAsync(doc.ProjectId, period, period, batchSize: 1);
            Assert.True(await UntilAsync(() => CountAsync("doc.CellValue", period), 1), "The first cell of the year was not returned.");

            await using var calculation = new SqlConnection(sql.ConnectionString);
            await calculation.OpenAsync();
            await RunAsync(calculation, $"""
                BEGIN TRANSACTION;
                UPDATE doc.CellValue SET ValueNumeric = 79
                 WHERE PeriodKey = {period} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]};
                UPDATE i SET ModifiedAt = SYSUTCDATETIME()
                  FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
                 WHERE i.PeriodKey = {period} AND r.Id = {doc.RowIds[0]};
                """);
            var waits = await UntilAsync(
                () => ScalarAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM (SELECT TOP (1) 1 AS x FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {calculation.ServerProcessId}) AS w"),
                1);
            await RunAsync(calculation, "COMMIT;");

            var failure = await Assert.ThrowsAsync<SqlException>(() => restore);
            Assert.True(waits, "The undo did not wait for the calculation.");
            Assert.Equal(50999, failure.Number);
            Assert.Equal(79m, await ValueAsync(doc, 0, 1));
        }
        finally
        {
            await ReturnAfterAllAsync(doc, period, restore);
        }
    }

    /// <summary>
    /// The month goes back for good, also when the test has failed: waits for the return of the test, takes the failing trigger away, undoes the edit (a number
    /// that differs from the archive stops a return, 50011) and returns the month as the product does.
    /// </summary>
    private async Task ReturnAfterAllAsync(TestDocument doc, int period, Task? restore)
    {
        if (restore is not null)
        {
            try
            {
                await restore;
            }
            catch (Exception failure) when (failure is SqlException or InvalidOperationException)
            {
                // The failure the test has asked for, or a connection that a red test has closed: the trigger below goes in any case, or it
                // would fail other tests of the shared database.
            }
        }

        await ExecuteAsync($"""
            DROP TRIGGER IF EXISTS doc.TR_RestoreFailTest;
            UPDATE d SET ValueNumeric = a.ValueNumeric
              FROM doc.CellValue AS d JOIN arc.CellValue AS a ON a.PeriodKey = d.PeriodKey AND a.TableRowId = d.TableRowId AND a.ColumnDefId = d.ColumnDefId
             WHERE d.PeriodKey = {period} AND d.TableRowId IN ({doc.RowIds[0]}, {doc.RowIds[1]});
            """);
        await RestoreAsync(doc.ProjectId, period, period);
    }

    private static async Task<bool> UntilAsync(Func<Task<int>> read, int expected)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await read() == expected)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }
}
