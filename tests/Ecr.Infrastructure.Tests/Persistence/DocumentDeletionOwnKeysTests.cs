using System.Data.Common;
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F382: the deletion of a small document reads and locks only its own rows and cells, whatever other projects keep in the same period.
/// </summary>
/// <remarks>
/// Before: one statement over the tables read all 120,000 cells of the period, with locks of update, to delete 150.
/// Break: a statement without its FORCESEEK, or by the bounds of the own keys - the first test names it by its plan.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class DocumentDeletionOwnKeysTests(SqlServerFixture sql)
{
    private const int OwnRows = 50;
    private const int ForeignRows = 40_000;
    private const int LockTimeout = 1222;

    private static readonly string[] Watched = ["CellValue", "CellStyle", "CellFormulaOverride", "TableRow"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_small_document_is_deleted_without_reading_the_cells_of_others()
    {
        var (mine, other) = await ArrangeAsync();
        try
        {
            var watch = new DeleteWatch();
            await using (var db = Context(watch))
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await new DocumentDeletionStore(db).DeleteAsync(mine.DocumentId, CancellationToken.None);
                await transaction.RollbackAsync();
            }

            Assert.NotEmpty(watch.Recorder.Commands);
            List<PlanStep> steps;
            await using (var connection = await OpenAsync())
            await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
            {
                steps = await PlanStep.ReplayAsync(connection, transaction, watch.Recorder);
                await transaction.RollbackAsync();
            }

            var text = string.Join('\n', steps);
            // Every table really has its statement, else nothing is proven about it.
            Assert.All(Watched, table => Assert.True(steps.Any(s => s.Table == table), $"no step on {table}:\n{text}"));
            var own = (OwnRows + mine.RowIds.Count) * mine.ColumnDefIds.Count;
            var wide = steps.Where(s => Watched.Contains(s.Table) && s.Rows > own).ToList();
            Assert.True(wide.Count == 0, $"more than {own} rows read:\n{string.Join('\n', wide)}\nall:\n{text}");
        }
        finally
        {
            await FreeAsync(mine, other);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_deletion_and_an_edit_in_another_project_do_not_wait_for_each_other()
    {
        var (mine, other) = await ArrangeAsync();
        try
        {
            var foreign = await ForeignRowsAsync(mine, other);
            await using var editor = await OpenAsync();
            await using var edit = (SqlTransaction)await editor.BeginTransactionAsync();
            await RunAsync(editor, edit, Edit(other, foreign[0]));

            await using var db = Context();
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000;");
            await using var deletion = await db.Database.BeginTransactionAsync();

            // The other project holds a cell and its row; the deletion goes past it.
            var cells = 0;
            var stopped = await Record.ExceptionAsync(
                async () => cells = await new DocumentDeletionStore(db).DeleteAsync(mine.DocumentId, CancellationToken.None));
            Assert.False(stopped?.GetBaseException() is SqlException { Number: LockTimeout }, "the deletion waited for a cell of another project");
            Assert.Null(stopped);
            Assert.True(cells >= OwnRows * mine.ColumnDefIds.Count, $"{cells} cells deleted");

            // And the deletion, not yet finished, holds no row next to its own.
            await RunAsync(editor, edit, "SET LOCK_TIMEOUT 5000;");
            foreach (var row in foreign)
            {
                await RunAsync(editor, edit, Edit(other, row));
            }

            await edit.CommitAsync();
            await deletion.CommitAsync();

            await using var check = await OpenAsync();
            Assert.Equal(0, await CountAsync(check, $"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId = {mine.TableInstanceId}"));
            foreach (var table in Watched[..3])
            {
                Assert.Equal(0, await CountAsync(check, $"SELECT COUNT(*) FROM doc.{table} x WHERE x.PeriodKey = {mine.PeriodKey.Value} AND NOT EXISTS (SELECT 1 FROM doc.TableRow r WHERE r.PeriodKey = x.PeriodKey AND r.Id = x.TableRowId) AND x.TableRowId BETWEEN {foreign[0] - 1} AND {foreign[^1] + 1}"));
            }

            Assert.Equal(
                ForeignRows + other.RowIds.Count,
                await CountAsync(check, $"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = {other.PeriodKey.Value} AND TableInstanceId = {other.TableInstanceId}"));
            Assert.Equal(
                foreign.Count,
                await CountAsync(check, $"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {other.PeriodKey.Value} AND ColumnDefId = {other.ColumnDefIds[0]} AND ValueNumeric = 7"));
        }
        finally
        {
            await FreeAsync(mine, other);
        }
    }

    private static string Edit(TestDocument other, long row) => string.Create(CultureInfo.InvariantCulture, $"""
        UPDATE doc.CellValue SET ValueNumeric = 7 WHERE PeriodKey = {other.PeriodKey.Value} AND TableRowId = {row} AND ColumnDefId = {other.ColumnDefIds[0]};
        UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {other.PeriodKey.Value} AND Id = {row};
        """);

    /// <summary>Two documents of two projects in one period, their rows in turn, each with a style and a mark; by default one own row for 800 of the other.</summary>
    private async Task<(TestDocument Mine, TestDocument Other)> ArrangeAsync(int ownRows = OwnRows, int foreignRows = ForeignRows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var mine = await builder.BuildAsync(columnCount: 3, rowCount: 1);
        var other = await builder.BuildAsync(columnCount: 3, rowCount: 1);
        await using var connection = await OpenAsync();
        await RunAsync(connection, null, string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @step int = {(foreignRows / ownRows) + 1}, @all int = {foreignRows + ownRows}, @value sql_variant, @first bigint;
            EXEC sys.sp_sequence_get_range @sequence_name = N'doc.TableRowSeq', @range_size = @all, @range_first_value = @value OUTPUT;
            SET @first = CAST(@value AS bigint);
            CREATE TABLE #new (Id bigint NOT NULL PRIMARY KEY, N int NOT NULL, Own bit NOT NULL);
            INSERT #new (Id, N, Own)
            SELECT @first + z.N - 1, z.N, IIF(z.N % @step = @step / 2, 1, 0)
            FROM   (SELECT TOP (@all) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns x CROSS JOIN sys.all_columns y) z;

            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT {mine.PeriodKey.Value}, n.Id, IIF(n.Own = 1, {mine.TableInstanceId}, {other.TableInstanceId}), CONCAT(N'M', n.N),
                   IIF(n.Own = 1, {mine.RowDefIds[0]}, {other.RowDefIds[0]}), 1000 + n.N, 0, 0, SYSUTCDATETIME()
            FROM   #new n;

            CREATE TABLE #columns (Own bit NOT NULL, ColumnDefId int NOT NULL, TableDefId int NOT NULL);
            INSERT #columns VALUES {Columns(1, mine)}, {Columns(0, other)};

            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {mine.PeriodKey.Value}, n.Id, c.ColumnDefId, c.TableDefId, 1.5, 0, 0 FROM #new n JOIN #columns c ON c.Own = n.Own;
            {Marks(mine, other)}
            UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellStyle;
            UPDATE STATISTICS doc.CellFormulaOverride; UPDATE STATISTICS doc.TableInstance;
            """));
        return (mine, other);
    }

    private static string Columns(int own, TestDocument doc)
        => string.Join(", ", doc.ColumnDefIds.Select(c => string.Create(CultureInfo.InvariantCulture, $"({own}, {c}, {doc.TableDefId})")));

    private static string Marks(TestDocument mine, TestDocument other) => string.Create(CultureInfo.InvariantCulture, $"""
        DECLARE @user int = (SELECT MIN(Id) FROM sec.[User]);
        INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedByUserId, UpdatedAt)
        SELECT {mine.PeriodKey.Value}, n.Id, IIF(n.Own = 1, {mine.ColumnDefIds[0]}, {other.ColumnDefIds[0]}), '#ABCDEF', 0, @user, SYSUTCDATETIME() FROM #new n;
        INSERT doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind)
        SELECT {mine.PeriodKey.Value}, n.Id, IIF(n.Own = 1, {mine.ColumnDefIds[0]}, {other.ColumnDefIds[0]}), IIF(n.Own = 1, {mine.TableInstanceId}, {other.TableInstanceId}),
               N'typed', @user, SYSUTCDATETIME(), 0
        FROM   #new n;
        """);

    /// <summary>The rows of the other project right before and after each of the first own ones.</summary>
    private async Task<List<long>> ForeignRowsAsync(TestDocument mine, TestDocument other)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(CultureInfo.InvariantCulture, $"""
            SELECT f.Id
            FROM   (SELECT TOP (10) Id FROM doc.TableRow WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId = {mine.TableInstanceId} AND RowKey LIKE N'M%' ORDER BY Id) o
            JOIN   doc.TableRow f ON f.PeriodKey = {other.PeriodKey.Value} AND f.Id IN (o.Id - 1, o.Id + 1) AND f.TableInstanceId = {other.TableInstanceId}
            ORDER BY f.Id;
            """);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetInt64(0));
        }

        Assert.Equal(20, rows.Count);
        return rows;
    }

    /// <summary>The database is shared and has a limit of size: what this test filled goes again.</summary>
    private async Task FreeAsync(params TestDocument[] documents)
    {
        await using var connection = await OpenAsync();
        foreach (var doc in documents)
        {
            await RunAsync(connection, null, string.Create(CultureInfo.InvariantCulture, $"""
                DECLARE @some TABLE (Id bigint NOT NULL PRIMARY KEY);
                WHILE 1 = 1
                BEGIN
                    DELETE @some;
                    INSERT @some (Id) SELECT TOP (5000) Id FROM doc.TableRow WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId};
                    IF @@ROWCOUNT = 0 BREAK;
                    DELETE x FROM @some i JOIN doc.CellStyle x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                    DELETE x FROM @some i JOIN doc.CellFormulaOverride x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                    DELETE x FROM @some i JOIN doc.CellValue x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                    DELETE x FROM @some i JOIN doc.TableRow x ON x.PeriodKey = {doc.PeriodKey.Value} AND x.Id = i.Id OPTION (RECOMPILE);
                    CHECKPOINT;
                END;
                """));
        }
    }

    private EcrDbContext Context(params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(interceptors).Options);

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task RunAsync(SqlConnection connection, SqlTransaction? transaction, string text)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountAsync(SqlConnection connection, FormattableString text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text.ToString(CultureInfo.InvariantCulture);
        command.CommandTimeout = 300;
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Keeps the statements that delete rows of the document or what hangs on them.</summary>
    private sealed class DeleteWatch : DbCommandInterceptor
    {
        public PlanRecorder Recorder { get; } = new();

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var text = command.CommandText.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);
            if (text.Contains("DELETE", StringComparison.Ordinal)
                && Watched.Any(t => text.Contains("doc." + t, StringComparison.Ordinal)))
            {
                Recorder.Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("doc.CellValue c WITH", StringComparison.Ordinal)) // the list of the own rows
            {
                Recorder.Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
