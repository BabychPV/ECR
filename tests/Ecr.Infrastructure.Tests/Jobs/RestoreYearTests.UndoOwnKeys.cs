using System.Globalization;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class RestoreYearTests
{
    /// <summary>
    /// F388: a failed return takes its partial copy back, while somebody edits a document of another project in the same period. The undo touches
    /// only its own rows and cells, so it ends before that edit does.
    /// </summary>
    /// <remarks>
    /// Before: the undo joined all rows and cells of the period, with locks of update, and waited for the edit.
    /// MUTATION: remove FORCESEEK from the statements of the undo in <c>arc.usp_RestoreYear</c> - red by the time limit.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F388")]
    public async Task The_undo_of_a_failed_return_does_not_wait_for_an_edit_in_another_project()
    {
        const int period = 208107;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await DocumentAsync(period);
        await FillAsync(doc, 2_000);
        // The last cell of the last row: the return fails when all but the last portion are back.
        await ExecuteAsync($"""
            UPDATE doc.CellValue SET ValueNumeric = 88
             WHERE PeriodKey = {period} AND ColumnDefId = {doc.ColumnDefIds[2]} AND TableRowId = (SELECT MAX(Id) FROM doc.TableRow WHERE PeriodKey = {period});
            """);
        var entry = await PermitEntryAsync();
        await SplitAsync(doc, 2_000, entry);
        await ArchiveAsync(doc.ProjectId, period, period);
        var other = await DocumentAsync(period);
        await FillAsync(other, 40_000);
        await SplitAsync(other, 2_000, entry);
        Task? restore = null;
        try
        {
            await FailAtMarkedCellAsync(period);
            var own = $"SELECT CAST(COUNT(*) AS int) FROM doc.TableRow r JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id WHERE r.PeriodKey = {period} AND r.TableInstanceId = {doc.TableInstanceId}";
            await using var returning = new SqlConnection(new SqlConnectionStringBuilder(sql.ConnectionString) { CommandTimeout = 300 }.ConnectionString);
            await returning.OpenAsync();
            restore = RunAsync(returning, $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period}, @BatchSize = 1000");
            Assert.True(await UntilAsync(async () => await ScalarAsync<int>(own) >= 5_000 ? 1 : 0, 1), "The cells of the year were not returned.");

            await using var editor = new SqlConnection(sql.ConnectionString);
            await editor.OpenAsync();
            await RunAsync(editor, $"""
                DECLARE @held TABLE (Id bigint NOT NULL PRIMARY KEY);
                INSERT @held SELECT TOP (20) Id FROM doc.TableRow WHERE PeriodKey = {period} AND TableInstanceId = {other.TableInstanceId} AND RowKey LIKE N'F%' ORDER BY Id;
                BEGIN TRANSACTION;
                UPDATE r SET ModifiedAt = SYSUTCDATETIME() FROM @held h JOIN doc.TableRow r ON r.PeriodKey = {period} AND r.Id = h.Id;
                UPDATE c SET ValueNumeric = 5 FROM @held h JOIN doc.CellValue c ON c.PeriodKey = {period} AND c.TableRowId = h.Id;
                UPDATE s SET IsBold = 1 FROM @held h JOIN doc.CellStyle s ON s.PeriodKey = {period} AND s.TableRowId = h.Id;
                UPDATE o SET SetAt = SYSUTCDATETIME() FROM @held h JOIN doc.CellFormulaOverride o ON o.PeriodKey = {period} AND o.TableRowId = h.Id;
                UPDATE doc.CellPermitPart SET ValueNumeric = 5 WHERE PeriodKey = {period} AND DocumentId = {other.DocumentId} AND RowKey LIKE N'F1%';
                """);

            var first = await Task.WhenAny(restore, Task.Delay(TimeSpan.FromSeconds(60)));
            var waited = first != restore;
            var waitsFor = waited
                ? await ScalarAsync<string>($"SELECT ISNULL((SELECT TOP (1) CONCAT(OBJECT_NAME(p.object_id), N', index ', p.index_id, N', ', r.wait_type) FROM sys.dm_exec_requests r LEFT JOIN sys.partitions p ON r.wait_resource LIKE CONCAT(N'KEY: ', DB_ID(), N':', p.hobt_id, N' (%') WHERE r.blocking_session_id = {editor.ServerProcessId}), N'?')")
                : string.Empty;
            await RunAsync(editor, "COMMIT;");
            var failure = await Assert.ThrowsAsync<SqlException>(() => restore);

            Assert.False(waited, $"The undo waited for the edit in the other project: {waitsFor}");
            Assert.Equal(50999, failure.Number);
            Assert.Equal(0, await ScalarAsync<int>(own));
            Assert.Equal(0, await ScalarAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM doc.TableRow WHERE PeriodKey = {period} AND TableInstanceId = {doc.TableInstanceId}"));
            Assert.Equal(0, await PartCountAsync("doc", period, doc));
            Assert.Equal(2_000, await PartCountAsync("doc", period, other));
            Assert.Equal(40_000 * 3, await ScalarAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM doc.TableRow r JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id WHERE r.PeriodKey = {period} AND r.TableInstanceId = {other.TableInstanceId} AND r.RowKey LIKE N'F%'"));
        }
        finally
        {
            await ReturnAfterAllAsync(doc, period, restore);
            await EmptyAsync(doc);
            await EmptyAsync(other);
        }
    }

    /// <summary>
    /// F388: a large table goes back in parts of one transaction, so the server never swaps the row locks of the undo for the lock of a whole table,
    /// which would stop every project.
    /// </summary>
    /// <remarks>MUTATION: <c>@uMost</c> of 20,000 in <c>arc.usp_RestoreYear</c> - red, the tables are named.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F388")]
    public async Task The_undo_of_a_large_table_does_not_lock_a_whole_table()
    {
        const int period = 208108;
        const int rows = 8_000;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await DocumentAsync(period);
        await FillAsync(doc, rows);
        await ExecuteAsync($"""
            UPDATE doc.CellValue SET ValueNumeric = 88
             WHERE PeriodKey = {period} AND ColumnDefId = {doc.ColumnDefIds[2]} AND TableRowId = (SELECT MAX(Id) FROM doc.TableRow WHERE PeriodKey = {period});
            """);
        await SplitAsync(doc, rows, await PermitEntryAsync());
        await ArchiveAsync(doc.ProjectId, period, period);
        Task? restore = null;
        try
        {
            await FailAtMarkedCellAsync(period);
            var cells = $"SELECT CAST(COUNT(*) AS int) FROM doc.CellValue WHERE PeriodKey = {period}";
            await using var returning = new SqlConnection(new SqlConnectionStringBuilder(sql.ConnectionString) { CommandTimeout = 300 }.ConnectionString);
            await returning.OpenAsync();
            restore = RunAsync(returning, $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period}, @BatchSize = 1000");
            Assert.True(await UntilAsync(async () => await ScalarAsync<int>(cells) >= (rows * 3) - 1_000 ? 1 : 0, 1), "The cells of the year were not returned.");
            // The insert of the last portion waits in the trigger: from here on it is the undo.
            var before = await WholeLocksAsync(period);
            var failure = await Assert.ThrowsAsync<SqlException>(() => restore);
            var after = await WholeLocksAsync(period);

            Assert.Equal(50999, failure.Number);
            Assert.Equal(0, await ScalarAsync<int>(cells));
            foreach (var table in new[] { "TableRow", "CellStyle", "CellFormulaOverride", "CellPermitPart" })
            {
                Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.{table} WHERE PeriodKey = {period}"));
            }

            Assert.Equal(before, after);
        }
        finally
        {
            await ReturnAfterAllAsync(doc, period, restore);
            await EmptyAsync(doc);
        }
    }

    /// <summary>How often the server has taken a whole table while it worked in this period: "table number" for each table.</summary>
    private Task<string> WholeLocksAsync(int period)
        => ScalarAsync<string>($"""
            SELECT STRING_AGG(CONCAT(t.name, N' ', t.Locks), N', ') WITHIN GROUP (ORDER BY t.name)
            FROM (SELECT o.name, SUM(s.index_lock_promotion_count) AS Locks
                    FROM (VALUES (N'TableRow'), (N'CellValue'), (N'CellStyle'), (N'CellFormulaOverride'), (N'CellPermitPart')) AS o(name)
                   CROSS APPLY sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID(CONCAT(N'doc.', o.name)), NULL, NULL) AS s
                    JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
                    JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id
                    JOIN sys.partition_functions AS pf ON pf.function_id = ps.function_id
                   WHERE s.partition_number = 1 + (SELECT COUNT(*) FROM sys.partition_range_values AS v
                                                    WHERE v.function_id = pf.function_id
                                                      AND CAST(v.value AS int) < {period} + CAST(pf.boundary_value_on_right AS int))
                   GROUP BY o.name) AS t
            """);

    /// <summary>The return fails at the cell with 88, after the pause in which the test looks at what is back.</summary>
    private Task FailAtMarkedCellAsync(int period)
        => ExecuteAsync($"""
            CREATE TRIGGER doc.TR_RestoreFailTest ON doc.CellValue AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {period} AND ValueNumeric = 88)
                BEGIN
                    WAITFOR DELAY '00:00:04';
                    THROW 50999, N'Artificial failure of the insert of a cell (test).', 1;
                END;
            END
            """);

    /// <summary>A month part of a permit for so many rows of <see cref="FillAsync"/>.</summary>
    private Task SplitAsync(TestDocument doc, int rows, long entryId)
        => ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO doc.CellPermitPart
                (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            SELECT TOP ({rows}) {doc.PeriodKey.Value}, {doc.DocumentId}, {doc.TableDefId}, NULL, r.RowKey, {doc.ColumnDefIds[1]}, 1, {entryId}, '2081-01-01', '2081-01-31', 5.5
              FROM doc.TableRow AS r WHERE r.PeriodKey = {doc.PeriodKey.Value} AND r.TableInstanceId = {doc.TableInstanceId} AND r.RowKey LIKE N'F%';
            UPDATE STATISTICS doc.CellPermitPart;
            """));

    /// <summary>Rows with three cells, a style and a mark each.</summary>
    private Task FillAsync(TestDocument doc, int rows)
        => ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @user int = (SELECT MIN(Id) FROM sec.[User]), @value sql_variant, @first bigint;
            EXEC sys.sp_sequence_get_range @sequence_name = N'doc.TableRowSeq', @range_size = {rows}, @range_first_value = @value OUTPUT;
            SET @first = CAST(@value AS bigint);
            CREATE TABLE #new (Id bigint NOT NULL PRIMARY KEY, N int NOT NULL);
            INSERT #new (Id, N)
            SELECT @first + z.N - 1, z.N
            FROM   (SELECT TOP ({rows}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns x CROSS JOIN sys.all_columns y) z;
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT {doc.PeriodKey.Value}, n.Id, {doc.TableInstanceId}, CONCAT(N'F', n.N), {doc.RowDefIds[0]}, 1000 + n.N, 0, 0, SYSUTCDATETIME() FROM #new n;
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {doc.PeriodKey.Value}, n.Id, c.Id, {doc.TableDefId}, 1.5, 0, 0
            FROM   #new n CROSS JOIN (VALUES ({doc.ColumnDefIds[0]}), ({doc.ColumnDefIds[1]}), ({doc.ColumnDefIds[2]})) c(Id);
            INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedByUserId, UpdatedAt)
            SELECT {doc.PeriodKey.Value}, n.Id, {doc.ColumnDefIds[0]}, '#ABCDEF', 0, @user, SYSUTCDATETIME() FROM #new n;
            INSERT doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind)
            SELECT {doc.PeriodKey.Value}, n.Id, {doc.ColumnDefIds[0]}, {doc.TableInstanceId}, N'typed', @user, SYSUTCDATETIME(), 0 FROM #new n;
            UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellStyle; UPDATE STATISTICS doc.CellFormulaOverride;
            """));

    /// <summary>The database is shared and has a limit of size: what <see cref="FillAsync"/> wrote goes again.</summary>
    private Task EmptyAsync(TestDocument doc)
        => ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
            DELETE doc.CellPermitPart WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId};
            DECLARE @some TABLE (Id bigint NOT NULL PRIMARY KEY);
            WHILE 1 = 1
            BEGIN
                DELETE @some;
                INSERT @some (Id) SELECT TOP (5000) Id FROM doc.TableRow WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId} AND RowKey LIKE N'F%';
                IF @@ROWCOUNT = 0 BREAK;
                DELETE x FROM @some i JOIN doc.CellStyle x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                DELETE x FROM @some i JOIN doc.CellFormulaOverride x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                DELETE x FROM @some i JOIN doc.CellValue x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                DELETE x FROM @some i JOIN doc.TableRow x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.Id = i.Id OPTION (RECOMPILE);
                CHECKPOINT;
            END;
            """));
}
