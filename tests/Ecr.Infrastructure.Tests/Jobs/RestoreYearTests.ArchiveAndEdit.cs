// tests/Ecr.Infrastructure.Tests/Jobs/RestoreYearTests.ArchiveAndEdit.cs
using System.Globalization;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class RestoreYearTests
{
    /// <summary>
    /// The last step of the transfer of a year takes whole tables, the cells before the rows, while people go on working in the other years. An edit
    /// there has its row and then writes its cell, as every writer does. The edit is saved and the year is moved.
    /// </summary>
    /// <remarks>
    /// Mutation: in step 2 of <c>arc.usp_ArchiveYear</c> remove <c>SET DEADLOCK_PRIORITY LOW</c> and <c>SET LOCK_TIMEOUT 2000</c> - red, the edit can be
    /// the victim of a deadlock; let the CATCH of the loop throw at once - red, the transfer fails.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L3")]
    public async Task The_transfer_of_a_year_and_an_edit_in_another_year_both_end()
    {
        // A month of its own: the archive moves a whole month, and all tests have one database.
        const int archivedMonth = 208103;
        const int openMonth = 208203;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, archivedMonth, archivedMonth);
        var archived = await DocumentAsync(archivedMonth);
        await CellAsync(archived, 0, 1, 77m);
        var open = await DocumentAsync(openMonth);
        await CellAsync(open, 0, 1, 5m);

        await using var editor = new SqlConnection(sql.ConnectionString);
        await editor.OpenAsync();
        await RunAsync(editor, $"""
            SET LANGUAGE us_english;
            BEGIN TRANSACTION;
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {openMonth} AND Id = {open.RowIds[0]};
            """);

        var transfer = Record.ExceptionAsync(() => ArchiveAsync(archived.ProjectId, archivedMonth, archivedMonth));
        var waits = await UntilAsync(
            () => ScalarAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM (SELECT TOP (1) 1 AS x FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {editor.ServerProcessId}) AS w"),
            1);
        var edit = await Record.ExceptionAsync(() => RunAsync(editor, $"""
            UPDATE doc.CellValue SET ValueNumeric = 6
             WHERE PeriodKey = {openMonth} AND TableRowId = {open.RowIds[0]} AND ColumnDefId = {open.ColumnDefIds[1]};
            COMMIT;
            """));
        var transferred = await transfer;

        Assert.True(waits, $"The transfer did not wait for the edit: {transferred?.Message}");
        Assert.True(edit is null, $"The edit in another year: {edit?.Message}");
        Assert.True(transferred is null, $"The transfer of the year: {transferred?.Message}");
        Assert.Equal(6m, await ValueAsync(open, 0, 1));
        Assert.Equal(("ToArchive", "Completed"), await LastRunAsync(archived.ProjectId));
        Assert.Equal(
            77m,
            await ScalarAsync<decimal>(string.Create(
                CultureInfo.InvariantCulture,
                $"SELECT ValueNumeric FROM arc.CellValue WHERE PeriodKey = {archivedMonth} AND TableRowId = {archived.RowIds[0]}")));

        await RestoreAsync(archived.ProjectId, archivedMonth, archivedMonth);
    }

    /// <summary>
    /// A report reads the styles of the cells and, before it has read them to the end, asks for the rows. It takes no lock on a row (the database works
    /// with row versions), but it keeps the styles from being cleared. The report ends, and the year is moved after it.
    /// </summary>
    /// <remarks>
    /// The two readings are two connections of one program, so the server sees no ring: without the time limit both wait for good. Mutation: in step 2
    /// of <c>arc.usp_ArchiveYear</c> take only <c>TABLOCKX</c> on <c>doc.CellStyle</c> - red, the report ends with a timeout.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L3")]
    public async Task The_transfer_of_a_year_gives_way_to_a_report_that_reads_the_styles_and_then_the_rows()
    {
        const int month = 208104;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, month, month);
        var doc = await DocumentAsync(month);
        await CellAsync(doc, 0, 1, 77m);
        await using var report = new SqlConnection(sql.ConnectionString);
        await report.OpenAsync();
        await using var styles = report.CreateCommand();
        styles.CommandTimeout = 120;

        // Far more than the connection holds, so the statement is still at work after its first row.
        styles.CommandText = """
            SELECT s.IsBold, REPLICATE(CAST('x' AS varchar(max)), 100000) AS Filler
              FROM sys.all_objects AS o LEFT JOIN doc.CellStyle AS s ON s.PeriodKey = 208204
            """;
        Task<Exception?> transfer;
        bool waits;
        Exception? rows;
        await using (var reader = await styles.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            transfer = Record.ExceptionAsync(() => ArchiveAsync(doc.ProjectId, month, month));
            waits = await UntilAsync(
                () => ScalarAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM (SELECT TOP (1) 1 AS x FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {report.ServerProcessId}) AS w"),
                1);
            rows = await Record.ExceptionAsync(() => CountAsync("doc.TableRow", 208204).WaitAsync(TimeSpan.FromSeconds(20)));
            styles.Cancel();
        }

        var transferred = await transfer;

        Assert.True(waits, $"The transfer did not wait for the report: {transferred?.Message}");
        Assert.True(rows is null, $"The rows of the report: {rows?.Message}");
        Assert.True(transferred is null, $"The transfer of the year: {transferred?.Message}");
        Assert.Equal(("ToArchive", "Completed"), await LastRunAsync(doc.ProjectId));

        await RestoreAsync(doc.ProjectId, month, month);
    }

    /// <summary>
    /// The transfer takes two foreign keys away and gives them back. When one of them is missing, no waiting helps: it refuses at once, before the copy, and
    /// names the key and the procedure that gives it back.
    /// </summary>
    /// <remarks>Mutation: remove the check of the two keys in <c>arc.usp_ArchiveYear</c> - red, it tries again for 30 minutes.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L3")]
    public async Task The_transfer_of_a_year_refuses_at_once_when_a_foreign_key_is_missing()
    {
        const int month = 208105;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, month, month);
        var doc = await DocumentAsync(month);
        await CellAsync(doc, 0, 1, 77m);
        await ExecuteAsync("ALTER TABLE doc.CellValue DROP CONSTRAINT FK_CellValue_Row;");
        SqlException refusal;
        try
        {
            refusal = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, month, month));
        }
        finally
        {
            await ExecuteAsync("EXEC arc.usp_RestoreArchiveConstraints;");
        }

        Assert.True(refusal.Number == 50023, $"{refusal.Number}: {refusal.Message}");
        Assert.Contains("FK_CellValue_Row", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("usp_RestoreArchiveConstraints", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(77m, await ValueAsync(doc, 0, 1));
        Assert.Equal(0, await CountAsync("arc.CellValue", month));
    }

    private static async Task RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}
