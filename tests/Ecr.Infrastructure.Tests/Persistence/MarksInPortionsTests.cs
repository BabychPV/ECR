// tests/Ecr.Infrastructure.Tests/Persistence/MarksInPortionsTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Opening a returned project, or moving one to a version that binds its cells, may mark tens of thousands of typed numbers in one transaction. From about 5,000 locks of one statement SQL Server takes the
/// whole table until the commit, and a recalculation of any other project waits for it and is told "busy". The marks lock only themselves.
/// </summary>
/// <remarks>Mutations: a portion of a million; take the <c>ROWLOCK</c> away, then pages with the marks of others are locked.</remarks>
[Collection("SqlServer")]
public sealed class MarksInPortionsTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task Twelve_thousand_marks_do_not_lock_the_table_of_the_marks(bool afterMove)
    {
        const int marks = 12_000;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 5, rowCount: marks / 4);
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var bound = await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0));
        var month = doc.PeriodKey.Value;
        var text = doc.ColumnDefIds[0];
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext.CellSourceBinding
                (EntityFieldMapId, TableDefId, ColumnDefId, RowKey, Aggregation, IsStep, WindowKind, StartMonthOffset, StartDay, StartHour,
                 EndMonthOffset, EndDay, EndHour, AllowManualOverride, IsActive, CreatedByUserId, CreatedAt, ModifiedAt)
            SELECT b.EntityFieldMapId, b.TableDefId, c.Id, r.RowKey, b.Aggregation, b.IsStep, b.WindowKind, b.StartMonthOffset, b.StartDay, b.StartHour,
                   b.EndMonthOffset, b.EndDay, b.EndHour, b.AllowManualOverride, b.IsActive, b.CreatedByUserId, b.CreatedAt, b.ModifiedAt
              FROM ext.CellSourceBinding AS b
              JOIN cfg.ColumnDef AS c ON c.TableDefId = b.TableDefId AND c.Id <> {text}
              JOIN doc.TableRow AS r ON r.PeriodKey = {month} AND r.TableInstanceId = {doc.TableInstanceId}
             WHERE b.Id = {bound.Id} AND (c.Id <> b.ColumnDefId OR r.RowKey <> b.RowKey);
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, 5, 0, 0
              FROM doc.TableRow AS r
              JOIN cfg.ColumnDef AS c ON c.TableDefId = {doc.TableDefId} AND c.Id <> {text}
             WHERE r.PeriodKey = {month} AND r.TableInstanceId = {doc.TableInstanceId};
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            SELECT '2026-06-02', r.PeriodKey, {doc.DocumentId}, r.Id, r.RowKey, c.Id, NULL, N'5', {user}, N'UserEdit', 0, 0
              FROM doc.TableRow AS r
              JOIN cfg.ColumnDef AS c ON c.TableDefId = {doc.TableDefId} AND c.Id <> {text}
             WHERE r.PeriodKey = {month} AND r.TableInstanceId = {doc.TableInstanceId};
            """);

        await using var transaction = await db.Database.BeginTransactionAsync();
        var at = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc);
        if (afterMove)
        {
            var cells = await db.CellSourceBindings.AsNoTracking().Where(b => b.TableDefId == doc.TableDefId)
                .Select(b => new ConvertedCellTarget(b.Id, b.TableDefId, b.ColumnDefId, b.RowKey)).ToListAsync();
            Assert.Equal(marks, await new FieldMapConversionStore(db)
                .KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, at, CancellationToken.None));
        }
        else
        {
            await new FieldMapConversionStore(db).KeepHumanCellsOfReturnedMonthsAsync(doc.ProjectId, month, month, at, CancellationToken.None);
        }

        var locks = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(l.resource_type, ' ', l.request_mode) AS [Value]
              FROM sys.dm_tran_locks AS l
             WHERE l.request_session_id = @@SPID AND l.resource_database_id = DB_ID()
               AND (l.resource_associated_entity_id = OBJECT_ID(N'doc.CellFormulaOverride')
                    OR EXISTS (SELECT 1 FROM sys.partitions AS p
                                WHERE p.hobt_id = l.resource_associated_entity_id AND p.object_id = OBJECT_ID(N'doc.CellFormulaOverride')))
             GROUP BY l.resource_type, l.request_mode
            """).ToListAsync();
        var written = await db.CellFormulaOverrides.CountAsync(o => o.PeriodKeyValue == month && o.TableInstanceId == doc.TableInstanceId);
        await transaction.RollbackAsync();

        Assert.Equal(marks, written);
        Assert.Contains("KEY X", locks);
        Assert.DoesNotContain(locks, l => l is "OBJECT X" or "HOBT X" or "PAGE X");
    }
}
