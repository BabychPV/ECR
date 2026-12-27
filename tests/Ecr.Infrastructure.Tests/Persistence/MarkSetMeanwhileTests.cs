// tests/Ecr.Infrastructure.Tests/Persistence/MarkSetMeanwhileTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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
}
