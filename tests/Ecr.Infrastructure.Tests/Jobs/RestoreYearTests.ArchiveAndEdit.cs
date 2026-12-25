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

    private static async Task RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}
