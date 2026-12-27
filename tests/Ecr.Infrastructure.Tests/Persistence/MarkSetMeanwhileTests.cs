// tests/Ecr.Infrastructure.Tests/Persistence/MarkSetMeanwhileTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Two folds of one table may find the same typed number at the same moment, and both set its mark. The second must find it there and go on, not
/// fail on the key and leave its month without the numbers of the source.
/// </summary>
[Collection("SqlServer")]
public sealed class MarkSetMeanwhileTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_mark_that_another_fold_is_setting_is_waited_for_and_not_set_twice()
    {
        var (builder, doc, bound, rowKey, user) = await TypedCellAsync();
        await using var db = builder.CreateContext();
        var (month, row, column) = (doc.PeriodKey.Value, doc.RowIds[0], bound.ColumnDefId);

        // The other fold has set the mark and has not committed yet.
        await using var other = builder.CreateContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
            VALUES ({month}, {row}, {column}, {doc.TableInstanceId}, N'other', {user}, '2026-06-03', 1, {bound.Id});
            """);
        var session = await other.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS [Value]").SingleAsync();

        await using var own = builder.CreateContext();
        var marking = new FieldMapConversionStore(own).KeepHumanCellsAsManualAsync(
            [new ConvertedCellTarget(bound.Id, doc.TableDefId, column, rowKey)], "own", user,
            new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        var waits = false;
        for (var attempt = 0; attempt < 300 && !waits && !marking.IsCompleted; attempt++)
        {
            await Task.Delay(100);
            waits = await other.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE blocking_session_id = {session}")
                .SingleAsync() > 0;
        }

        await transaction.CommitAsync();
        var kept = await marking;

        Assert.True(waits, "The two did not meet: the test shows nothing.");
        Assert.Equal(1, kept[bound.Id]);
        var reasons = await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == month && o.TableRowId == row && o.ColumnDefId == column)
            .Select(o => o.Reason)
            .ToListAsync();
        Assert.Equal("other", Assert.Single(reasons));
    }

    /// <summary>
    /// A person binds a cell or converts a mapping, and the mark comes in the instant between the look and the insert: the transaction goes on with
    /// the mark that is there. Without that the person reads a general error.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_mark_set_in_the_instant_before_the_insert_does_not_end_the_transaction_of_a_person()
    {
        var (_, doc, bound, rowKey, user) = await TypedCellAsync();
        var meanwhile = new MarkMeanwhile(sql.ConnectionString, doc, bound, user);
        await using var own = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(meanwhile)
            .Options);

        await using var transaction = await own.Database.BeginTransactionAsync();
        var kept = await new FieldMapConversionStore(own).KeepHumanCellsAsManualAsync(
            [new ConvertedCellTarget(bound.Id, doc.TableDefId, bound.ColumnDefId, rowKey)], "own", user,
            new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        await transaction.CommitAsync();

        Assert.True(meanwhile.Met, "The two did not meet: the test shows nothing.");
        Assert.Equal(1, kept[bound.Id]);
        var reasons = await own.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == doc.PeriodKey.Value && o.TableRowId == doc.RowIds[0] && o.ColumnDefId == bound.ColumnDefId)
            .Select(o => o.Reason)
            .ToListAsync();
        Assert.Equal("other", Assert.Single(reasons));
    }

    /// <summary>The same when a person moves a project to another version, which binds the cell: the move goes on with the mark that is there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_mark_set_in_the_instant_before_the_insert_does_not_end_the_move_of_a_project()
    {
        var (_, doc, bound, rowKey, user) = await TypedCellAsync();
        var meanwhile = new MarkMeanwhile(sql.ConnectionString, doc, bound, user);
        await using var own = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(meanwhile)
            .Options);

        await using var transaction = await own.Database.BeginTransactionAsync();
        var set = await new FieldMapConversionStore(own).KeepHumanCellsOfProjectAsync(
            doc.ProjectId, [new ConvertedCellTarget(bound.Id, doc.TableDefId, bound.ColumnDefId, rowKey)], null, "own", user,
            new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        await transaction.CommitAsync();

        Assert.True(meanwhile.Met, "The two did not meet: the test shows nothing.");
        Assert.Equal(0, set);
        var reasons = await own.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == doc.PeriodKey.Value && o.TableRowId == doc.RowIds[0] && o.ColumnDefId == bound.ColumnDefId)
            .Select(o => o.Reason)
            .ToListAsync();
        Assert.Equal("other", Assert.Single(reasons));
    }

    /// <summary>A bound cell with a number that a person typed, without a mark.</summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Document, CellSourceBinding Binding, string RowKey, int UserId)> TypedCellAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var (month, row, column) = (doc.PeriodKey.Value, doc.RowIds[0], doc.ColumnDefIds[1]);
        var bound = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
        await db.Database.ExecuteSqlAsync($"""
            DELETE doc.CellValue WHERE PeriodKey = {month} AND TableRowId = {row} AND ColumnDefId = {column};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({month}, {row}, {column}, {doc.TableDefId}, 5, 0, 0);
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ('2026-06-02', {month}, {doc.DocumentId}, {row}, {rowKey}, {column}, NULL, N'5', {user}, N'UserEdit', 0, 0);
            """);

        return (builder, doc, bound, rowKey, user);
    }

    /// <summary>
    /// Before the first command that sets marks, another connection sets the mark, and the command meets the key: the same insert on its own
    /// connection gives the error of the server, which nothing else can make at a chosen moment.
    /// </summary>
    private sealed class MarkMeanwhile(string connectionString, TestDocument doc, CellSourceBinding bound, int userId) : DbCommandInterceptor
    {
        public bool Met { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Met && command.CommandText.Contains("INSERT INTO doc.CellFormulaOverride", StringComparison.Ordinal))
            {
                Met = true;
                await using var other = new SqlConnection(connectionString);
                await other.OpenAsync(cancellationToken);
                await MarkAsync(other, null, cancellationToken);
                await MarkAsync((SqlConnection)command.Connection!, (SqlTransaction?)command.Transaction, cancellationToken);
            }

            return result;
        }

        private async Task MarkAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken ct)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
                VALUES (@month, @row, @column, @instance, N'other', @user, '2026-06-03', 1, @binding);
                """;
            insert.Parameters.AddWithValue("@month", doc.PeriodKey.Value);
            insert.Parameters.AddWithValue("@row", doc.RowIds[0]);
            insert.Parameters.AddWithValue("@column", bound.ColumnDefId);
            insert.Parameters.AddWithValue("@instance", doc.TableInstanceId);
            insert.Parameters.AddWithValue("@user", userId);
            insert.Parameters.AddWithValue("@binding", bound.Id);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }
}
