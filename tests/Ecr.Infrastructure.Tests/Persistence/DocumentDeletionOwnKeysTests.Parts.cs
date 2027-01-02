using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class DocumentDeletionOwnKeysTests
{
    private const int LargeRows = 6_000;
    private const int OwnValues = 30;
    private const int ForeignValues = 20_000;

    /// <summary>The foreign value that <see cref="ValuesAsync"/> stores first (its number divides by 100).</summary>
    private const int FirstStored = 100 - OwnValues;

    private static readonly DateTime From = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A large document goes in parts of one transaction: the server never swaps the row locks for the lock of a whole table.</summary>
    /// <remarks>MUTATION: <c>PartKeys</c> of 15,000 - the tables are locked, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_large_document_is_deleted_without_the_lock_of_a_whole_table()
    {
        var (mine, other) = await ArrangeAsync(LargeRows, LargeRows);
        try
        {
            await ValuesAsync(mine, LargeRows, 0);
            await using var db = Context();
            var foreign = await db.TableRows.Where(x => x.PeriodKeyValue == other.PeriodKey.Value && x.TableInstanceId == other.TableInstanceId)
                .OrderByDescending(x => x.Id).Select(x => x.Id).Take(20).ToListAsync();
            await using var deletion = await db.Database.BeginTransactionAsync();
            var cells = await new DocumentDeletionStore(db).DeleteAsync(mine.DocumentId, CancellationToken.None);

            var locks = await db.Database.SqlQueryRaw<string>("""
                SELECT CONCAT(OBJECT_NAME(CAST(resource_associated_entity_id AS int)), N' ', request_mode) AS Value
                FROM   sys.dm_tran_locks
                WHERE  request_session_id = @@SPID AND resource_database_id = DB_ID() AND resource_type = N'OBJECT'
                  AND  resource_subtype = N'' -- not UPDSTATS and the like: they lock a part of the metadata, not the rows
                """).ToListAsync();
            string[] tables = [.. Watched, "RowWindowValue", "WaitingCellValue"];
            Assert.All(tables, t => Assert.Contains(locks, l => l.StartsWith(t + " ", StringComparison.Ordinal)));
            var whole = locks.Where(l => tables.Any(t => l.StartsWith(t + " ", StringComparison.Ordinal)) && !l.EndsWith(" IX", StringComparison.Ordinal) && !l.EndsWith(" IS", StringComparison.Ordinal)).ToList();
            Assert.True(whole.Count == 0, $"locks of whole tables: {string.Join(", ", whole)}");

            // The deletion is not finished and an edit next to it goes on.
            await using var editor = await OpenAsync();
            await RunAsync(editor, null, "SET LOCK_TIMEOUT 5000;");
            foreach (var row in foreign)
            {
                await RunAsync(editor, null, Edit(other, row));
            }

            await deletion.CommitAsync();
            Assert.Equal(LargeRows * mine.ColumnDefIds.Count, cells);
            await AssertGoneAsync(mine);
        }
        finally
        {
            await FreeAsync(mine, other);
        }
    }

    /// <summary>The values from PI and those that wait for an approved month: the deletion takes its own and goes past the locked ones of others.</summary>
    /// <remarks>
    /// Before: the values of the row windows were looked for by a scan of the period with locks of update.
    /// The locked value of the other project is stored before the own ones: a scan for an id ends at the row it has found.
    /// MUTATION: <c>INDEX (PK_RowWindowValue), FORCESCAN</c> instead of the seek of the window values, or FORCESCAN by instance - it waits, red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_deletion_does_not_wait_for_values_of_the_source_in_another_project()
    {
        var mine = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 3, rowCount: 1);
        var foreignTable = await ValuesAsync(mine, OwnValues, ForeignValues);
        try
        {
            await using var editor = await OpenAsync();
            await using var edit = (SqlTransaction)await editor.BeginTransactionAsync();
            await RunAsync(editor, edit, Touch(mine, foreignTable, FirstStored, FirstStored));

            await using var db = Context();
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000;");
            await using var deletion = await db.Database.BeginTransactionAsync();
            var stopped = await Record.ExceptionAsync(() => new DocumentDeletionStore(db).DeleteAsync(mine.DocumentId, CancellationToken.None));
            Assert.False(stopped?.GetBaseException() is SqlException { Number: LockTimeout }, $"the deletion waited for a value of another project: {stopped?.StackTrace}");
            Assert.Null(stopped);

            await RunAsync(editor, edit, "SET LOCK_TIMEOUT 5000;");
            await RunAsync(editor, edit, Touch(mine, foreignTable, 1, 300));
            await edit.CommitAsync();
            await deletion.CommitAsync();

            await AssertGoneAsync(mine);
            await using var check = await OpenAsync();
            foreach (var table in new[] { "RowWindowValue", "CellSourceValue", "WaitingCellValue" })
            {
                Assert.Equal(ForeignValues, await CountAsync(check, $"SELECT COUNT(*) FROM ext.{table} WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable} + 1 AND {foreignTable + ForeignValues}"));
            }
        }
        finally
        {
            await using var connection = await OpenAsync();
            await RunAsync(connection, null, string.Create(CultureInfo.InvariantCulture, $"""
                DELETE ext.RowWindowValue WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable} + 1 AND {foreignTable + ForeignValues};
                DELETE ext.CellSourceValue WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable} + 1 AND {foreignTable + ForeignValues};
                DELETE ext.WaitingCellValue WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable} + 1 AND {foreignTable + ForeignValues};
                """));
        }
    }

    private static string Touch(TestDocument mine, long foreignTable, int from, int upTo) => string.Create(CultureInfo.InvariantCulture, $"""
        DECLARE @values TABLE (Id bigint NOT NULL PRIMARY KEY);
        INSERT @values SELECT Id FROM ext.RowWindowValue WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable + from} AND {foreignTable + upTo};
        UPDATE v SET PointCount = 2 FROM @values k JOIN ext.RowWindowValue v WITH (ROWLOCK, FORCESEEK (PK_RowWindowValue (PeriodKey, Id))) ON v.PeriodKey = {mine.PeriodKey.Value} AND v.Id = k.Id
        OPTION (LOOP JOIN);
        UPDATE ext.CellSourceValue SET PointCount = 2 WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable + from} AND {foreignTable + upTo};
        UPDATE ext.WaitingCellValue SET Value = N'2' WHERE PeriodKey = {mine.PeriodKey.Value} AND TableInstanceId BETWEEN {foreignTable + from} AND {foreignTable + upTo};
        """);

    /// <summary>
    /// Own values of the document, every second one of a window no longer current, and as many tables of others (<paramref name="foreign"/>), one value
    /// each. No foreign key leads from a value to its table, so those tables are only numbers. The answer is the number before the first.
    /// </summary>
    private async Task<long> ValuesAsync(TestDocument doc, int own, int foreign)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        var start = new ColumnDef(doc.TableDefId, EcrCode.Create($"START_{tag}"), Name("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(doc.TableDefId, EcrCode.Create($"END_{tag}"), Name("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();
        var binding = await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0));
        var entity = await db.EntityFieldMaps.Where(m => m.Id == binding.EntityFieldMapId).Select(m => m.SourceEntityId).SingleAsync();
        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var target = await db.ColumnDefs.SingleAsync(c => c.Id == doc.ColumnDefIds[1]);
        var map = RowWindowMap.Create(target, start, end, null, RowWindowSummaryKind.Total, isStep: true, unit);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();

        var foreignTable = 9_000_000_000_000 + (doc.TableInstanceId * 1_000_000);
        await using var connection = await OpenAsync();
        await RunAsync(connection, null, string.Create(CultureInfo.InvariantCulture, $$"""
            DECLARE @blockers nvarchar(max) = N'[]';
            CREATE TABLE #new (N int NOT NULL PRIMARY KEY, Ti bigint NOT NULL);
            INSERT #new (N, Ti)
            SELECT z.N, IIF(z.N <= {{own}}, {{doc.TableInstanceId}}, {{foreignTable}} + z.N - {{own}})
            FROM   (SELECT TOP ({{own + foreign}}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns x CROSS JOIN sys.all_columns y) z;

            INSERT ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc,
                                       Summary, ComputedBy, TargetUnitId, PointCount, Status, RetrievedAt, IsCurrent)
            SELECT {{doc.PeriodKey.Value}}, n.Ti, CONCAT(N'V', n.N), {{target.Id}}, {{map.Id}}, {{entity}}, N'tag', '{{From:s}}', '{{From.AddHours(1):s}}', 0, 0, {{unit}}, 1, N'Fetched',
                   '{{From:s}}', n.N % 2
            FROM   #new n ORDER BY n.N % 100, n.N;
            INSERT ext.CellSourceValue (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt)
            SELECT {{binding.Id}}, n.Ti, {{doc.PeriodKey.Value}}, 1, 50, 1, '{{From:s}}', '{{From.AddHours(1):s}}', '{{From:s}}' FROM #new n WHERE n.N = 1 OR n.N > {{own}};
            INSERT ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason, BlockersJson, BlockersHash, Since, LastSeenAt)
            SELECT {{doc.PeriodKey.Value}}, n.Ti, CONCAT(N'V', n.N), {{target.Id}}, 1, IIF(n.N <= {{own}}, {{doc.DocumentId}}, n.Ti), {{doc.TableDefId}}, N'1', 1, @blockers,
                   CAST(HASHBYTES('SHA2_256', @blockers) AS binary(32)), '{{From:s}}', '{{From:s}}'
            FROM   #new n;
            UPDATE STATISTICS ext.RowWindowValue; UPDATE STATISTICS ext.CellSourceValue; UPDATE STATISTICS ext.WaitingCellValue;
            """));
        return foreignTable;
    }

    private async Task AssertGoneAsync(TestDocument doc)
    {
        await using var check = await OpenAsync();
        foreach (var table in new[] { "doc.TableRow", "doc.CellFormulaOverride", "ext.RowWindowValue", "ext.CellSourceValue", "ext.WaitingCellValue" })
        {
            Assert.Equal(0, await CountAsync(check, $"SELECT COUNT(*) FROM {table} WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId}"));
        }

        Assert.Equal(0, await CountAsync(check, $"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} AND ColumnDefId = {doc.ColumnDefIds[0]}"));
        Assert.Equal(0, await CountAsync(check, $"SELECT COUNT(*) FROM doc.CellStyle WHERE PeriodKey = {doc.PeriodKey.Value} AND ColumnDefId = {doc.ColumnDefIds[0]}"));
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
