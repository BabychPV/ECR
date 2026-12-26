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
    /// Mutation: in step 2 of <c>arc.usp_ArchiveYear</c> remove <c>SET DEADLOCK_PRIORITY LOW</c> and <c>SET LOCK_TIMEOUT 1000</c> - red, the edit can be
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

    /// <summary>
    /// The same key goes while the transfer waits for the tables: the check before the copy has passed. No waiting helps then either. The transfer refuses
    /// with its next attempt and says that the copy stays; after the procedure it names, the same transfer ends.
    /// </summary>
    /// <remarks>
    /// Mutation: in step 2 of <c>arc.usp_ArchiveYear</c> remove the check of the keys at the start of an attempt - red, it tries again for 30 minutes (here
    /// until the limit of the command).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L3")]
    public async Task The_transfer_of_a_year_refuses_when_a_foreign_key_goes_while_it_waits_for_the_tables()
    {
        const int archivedMonth = 208106;
        const int openMonth = 208206;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, archivedMonth, archivedMonth);
        var archived = await DocumentAsync(archivedMonth);
        await CellAsync(archived, 0, 1, 77m);
        var open = await DocumentAsync(openMonth);
        await using var other = new SqlConnection(sql.ConnectionString);
        await other.OpenAsync();
        await RunAsync(other, $"""
            BEGIN TRANSACTION;
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {openMonth} AND Id = {open.RowIds[0]};
            """);

        bool waits;
        Exception? refusal;
        try
        {
            var transfer = Record.ExceptionAsync(() => ArchiveAsync(archived.ProjectId, archivedMonth, archivedMonth));
            waits = await UntilAsync(
                () => ScalarAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM (SELECT TOP (1) 1 AS x FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {other.ServerProcessId}) AS w"),
                1);
            await RunAsync(other, "ALTER TABLE doc.CellValue DROP CONSTRAINT FK_CellValue_Row; COMMIT;");
            refusal = await transfer;
        }
        finally
        {
            await RunAsync(other, "IF @@TRANCOUNT > 0 ROLLBACK;");
            await ExecuteAsync("EXEC arc.usp_RestoreArchiveConstraints;");
        }

        Assert.True(waits, $"The transfer did not wait for the other work: {refusal?.Message}");
        var told = Assert.IsType<SqlException>(refusal);
        Assert.True(told.Number == 50023, $"{told.Number}: {told.Message}");
        Assert.Contains("FK_CellValue_Row", told.Message, StringComparison.Ordinal);
        Assert.Contains("usp_RestoreArchiveConstraints", told.Message, StringComparison.Ordinal);
        Assert.Contains("the copy in the archive is complete", told.Message, StringComparison.Ordinal);
        Assert.Equal(("ToArchive", "Failed"), await LastRunAsync(archived.ProjectId));
        Assert.Equal(77m, await ValueAsync(archived, 0, 1));

        await ArchiveAsync(archived.ProjectId, archivedMonth, archivedMonth);

        Assert.Equal(("ToArchive", "Completed"), await LastRunAsync(archived.ProjectId));
        await RestoreAsync(archived.ProjectId, archivedMonth, archivedMonth);
    }

    /// <summary>
    /// The procedure that gives the keys back wants whole tables. Who saves a cell meanwhile stands behind it, so it gives up after some seconds, says so, and
    /// gives the key back when it is started again. When only the table the key points to is in use, the server says 1750, the same as for a table that
    /// has lost its own key: the text names both causes then.
    /// </summary>
    /// <remarks>
    /// Mutations: remove <c>SET LOCK_TIMEOUT</c> from <c>arc.usp_RestoreArchiveConstraints</c> - red, it waits until the limit of the command; take 1750 out
    /// of its CATCH - the row of the parent is red.
    /// </remarks>
    [Theory]
    [InlineData(false, "the tables of the documents are in use")]
    [InlineData(true, "Either doc.TableRow is in use, or it has lost its primary key (PeriodKey, Id)")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L3")]
    public async Task Giving_the_keys_back_ends_with_a_reason_while_the_tables_are_in_use(bool onlyTheParent, string cause)
    {
        var doc = await DocumentAsync(208207);
        await CellAsync(doc, 0, 1, 5m);
        await using var editor = new SqlConnection(sql.ConnectionString);
        await editor.OpenAsync();
        SqlException refusal;
        try
        {
            await ExecuteAsync("ALTER TABLE doc.CellValue DROP CONSTRAINT FK_CellValue_Row;");
            await RunAsync(editor, onlyTheParent
                ? $"""
                    BEGIN TRANSACTION;
                    UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = 208207 AND Id = {doc.RowIds[0]};
                    """
                : $"""
                    BEGIN TRANSACTION;
                    UPDATE doc.CellValue SET ValueNumeric = 6
                     WHERE PeriodKey = 208207 AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]};
                    """);
            refusal = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync("EXEC arc.usp_RestoreArchiveConstraints;"));
        }
        finally
        {
            await RunAsync(editor, "IF @@TRANCOUNT > 0 COMMIT;");
            await ExecuteAsync("EXEC arc.usp_RestoreArchiveConstraints;");
        }

        Assert.True(refusal.Number == 50024, $"{refusal.Number}: {refusal.Message}");
        Assert.Contains("FK_CellValue_Row", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(cause, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("start it again", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(onlyTheParent ? 5m : 6m, await ValueAsync(doc, 0, 1));
        Assert.Equal(1, await ScalarAsync<int>(TrustedRowKey));
    }

    /// <summary>Names of keys are unique in a schema only: a key of that name on a table of another schema is not the key that is missing.</summary>
    /// <remarks>Mutation: in <c>arc.usp_RestoreArchiveConstraints</c> look the keys up by the bare name in <c>sys.foreign_keys</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L3")]
    public async Task A_key_of_the_same_name_in_another_schema_does_not_count_as_the_missing_one()
    {
        int given;
        try
        {
            await ExecuteAsync("""
                CREATE TABLE itg.KeyNameProbe (
                    Id int NOT NULL CONSTRAINT PK_KeyNameProbe PRIMARY KEY,
                    ParentId int NULL CONSTRAINT FK_CellValue_Row REFERENCES itg.KeyNameProbe (Id));
                ALTER TABLE doc.CellValue DROP CONSTRAINT FK_CellValue_Row;
                """);
            await ExecuteAsync("EXEC arc.usp_RestoreArchiveConstraints;");
            given = await ScalarAsync<int>(TrustedRowKey);
        }
        finally
        {
            await ExecuteAsync("DROP TABLE IF EXISTS itg.KeyNameProbe;");
            await ExecuteAsync("EXEC arc.usp_RestoreArchiveConstraints;");
        }

        Assert.Equal(1, given);
    }

    /// <summary>1 when the key of the cells is there and the server trusts it.</summary>
    private const string TrustedRowKey =
        "SELECT COUNT(*) FROM sys.foreign_keys WHERE object_id = OBJECT_ID(N'doc.FK_CellValue_Row', N'F') AND is_not_trusted = 0";

    private static async Task RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}
