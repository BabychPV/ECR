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
        // A month of its own: the failed return leaves it in the archive, where it would stop the next test that archives the same month.
        const int period = 208101;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await DocumentAsync(period);
        await CellAsync(doc, 0, 1, 77m);
        await CellAsync(doc, 1, 2, 88m);
        await ArchiveAsync(doc.ProjectId, period, period);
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
        try
        {
            var restore = RestoreAsync(doc.ProjectId, period, period, batchSize: 1);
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
            await ExecuteAsync("DROP TRIGGER doc.TR_RestoreFailTest;");
        }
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
