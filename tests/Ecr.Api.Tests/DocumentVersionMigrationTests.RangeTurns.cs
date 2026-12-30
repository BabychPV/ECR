using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A range of a migration next to other writers of the same keys: it waits for its turn, and a lost deadlock repeats it.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    private const int TurnRows = 50; // one range

    /// <summary>
    /// A second connection makes the range lose a deadlock a given number of times. The range is repeated as a whole, so every value moves
    /// once; when the repeats are used up, the error comes out and nothing has moved.
    /// </summary>
    /// <remarks>
    /// The other connection holds a row that the range asks for after the cells, waits until the range stands behind it and then asks for a
    /// cell that the range has moved. Its priority is higher, so the victim is always the range. Rolling back to the savepoint gives the
    /// cell back and keeps the row, so the next attempt comes to the same place.
    /// MUTATION: no repeat in <c>RunRangeAsync</c> - the first two cases are red; repeat without a limit - the third is red.
    /// </remarks>
    [Theory]
    [InlineData(1, true)]
    [InlineData(DocumentVersionMigrationStore.RangeDeadlockRepeats, true)]
    [InlineData(DocumentVersionMigrationStore.RangeDeadlockRepeats + 1, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_that_loses_a_deadlock_is_repeated_as_a_whole(int times, bool moves)
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var before = await AggregatesAsync(s).ConfigureAwait(true);
        var row = await ScalarAsync(
            "SELECT CAST(MAX(Id) AS int) FROM doc.TableRow WHERE PeriodKey = @pk AND TableInstanceId = @ti", s).ConfigureAwait(true);
        var key = string.Create(CultureInfo.InvariantCulture, $"PeriodKey = {s.Doc.PeriodKey.Value} AND");
        var stats = new List<MigrationRangeStat>();

        await using var other = await OpenAsync().ConfigureAwait(true);
        using var watch = new SqlDeadlockWatch("DECLARE @removedRows");
        await RunAsync(
            other,
            $"SET DEADLOCK_PRIORITY HIGH; BEGIN TRANSACTION; UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE {key} Id = {row}; "
            + "SAVE TRANSACTION beforeCell;").ConfigureAwait(true);

        var move = MoveRangesAsync(s, targetRows, stats);
        for (var i = 0; i < times; i++)
        {
            await StandsBehindAsync(other, move).ConfigureAwait(true);
            await RunAsync(
                other,
                $"UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE {key} TableRowId = {row}; ROLLBACK TRANSACTION beforeCell;")
                .ConfigureAwait(true);
        }

        if (moves)
        {
            await StandsBehindAsync(other, move).ConfigureAwait(true); // the attempt that will succeed
            await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
            await move.ConfigureAwait(true);
        }
        else
        {
            var lost = await Assert.ThrowsAsync<SqlException>(() => move).ConfigureAwait(true);
            Assert.Equal(1205, lost.Number);
            await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        }

        Assert.Equal(times, watch.Victims.Count);
        Assert.All(watch.Victims, v => Assert.Contains("DECLARE @removedRows", v, StringComparison.Ordinal));
        Assert.Equal(before, await AggregatesAsync(s).ConfigureAwait(true));
        Assert.Equal(moves ? s.TargetVersionId : s.Doc.TemplateVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
        if (!moves)
        {
            Assert.Equal(0, CountMovedCells(s));
            return;
        }

        // Counted once, whatever the number of attempts: three cells and the row itself for each row.
        var range = Assert.Single(stats, x => x.Kind == "cells");
        Assert.InRange(range.Rows, TurnRows * 4L, (TurnRows * 5L) + 8);
        Assert.Equal(0, await ScalarAsync(
            "SELECT COUNT(*) FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId "
            + "WHERE cv.PeriodKey = @pk AND r.TableInstanceId = @ti AND cv.TableDefId = @oldTd", s).ConfigureAwait(true));
    }

    /// <summary>
    /// While another range over the same part of the table is at work, a range waits and holds none of the keys: that is the one order of
    /// locks of two migrations at once. After the other range it goes on by itself.
    /// </summary>
    /// <remarks>MUTATION: no <c>RangeTurnSql</c> at the start of the command - nobody comes to wait, red.</remarks>
    [Theory]
    [InlineData("cells")]
    [InlineData("index")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_waits_for_its_turn_and_holds_no_key_meanwhile(string kind)
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var before = await AggregatesAsync(s).ConfigureAwait(true);
        var stats = new List<MigrationRangeStat>();
        await using var other = await OpenAsync().ConfigureAwait(true);
        await TakeTurnAsync(other, kind, s.Doc.PeriodKey.Value).ConfigureAwait(true);

        var move = MoveRangesAsync(s, targetRows, stats);
        await StandsBehindAsync(other, move).ConfigureAwait(true);

        Assert.DoesNotContain(stats, x => x.Kind == kind);
        await using (var third = await OpenAsync().ConfigureAwait(true))
        {
            // Error 1222 when the waiting range holds any of these keys.
            await RunAsync(third, string.Create(CultureInfo.InvariantCulture, $"""
                SET LOCK_TIMEOUT 0;
                BEGIN TRANSACTION;
                UPDATE cv SET cv.IsEmpty = cv.IsEmpty
                FROM   doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
                WHERE  cv.PeriodKey = {s.Doc.PeriodKey.Value} AND r.TableInstanceId = {s.Doc.TableInstanceId};
                UPDATE doc.DocumentIndexValue SET ValueString = ValueString WHERE DocumentId = {s.Doc.DocumentId};
                ROLLBACK;
                """)).ConfigureAwait(true);
        }

        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        await move.ConfigureAwait(true);

        Assert.Contains(stats, x => x.Kind == kind);
        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
        Assert.Equal(before, await AggregatesAsync(s).ConfigureAwait(true));
    }

    /// <summary>A turn that does not come stops no migration: the range goes on without it.</summary>
    /// <remarks>MUTATION: the wait for the turn without <c>@LockTimeout</c> - the migration never ends, red by the time limit.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_that_gets_no_turn_goes_on_without_it()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await TakeTurnAsync(other, "cells", s.Doc.PeriodKey.Value).ConfigureAwait(true);

        await MoveRangesAsync(s, targetRows, [], turnTimeout: 200).WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);

        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
    }

    /// <summary>Two migrations at once over rows that alternate: both end, and neither ever loses a deadlock to the other.</summary>
    /// <remarks>
    /// The number of victims is asserted, not only the end: the repeat of a range would hide them.
    /// MUTATION: no <c>RangeTurnSql</c> at the start of the command - victims, red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task Two_migrations_over_alternating_rows_never_meet_in_a_deadlock()
    {
        using var watch = new SqlDeadlockWatch("DECLARE @removedRows");
        for (var round = 0; round < 5; round++)
        {
            var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
            var (b, rowsB) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
            await using (var connection = await OpenAsync().ConfigureAwait(true))
            {
                await RunAsync(connection, AlternatingRowsSql(a, b)).ConfigureAwait(true);
            }

            var before = (await AggregatesAsync(a).ConfigureAwait(true), await AggregatesAsync(b).ConfigureAwait(true));
            await Task.WhenAll(
                Task.Run(() => MoveRangesAsync(a, rowsA, [])), Task.Run(() => MoveRangesAsync(b, rowsB, []))).ConfigureAwait(true);

            Assert.Equal(before, (await AggregatesAsync(a).ConfigureAwait(true), await AggregatesAsync(b).ConfigureAwait(true)));
            Assert.Equal(a.TargetVersionId, await ProjectVersionAsync(a).ConfigureAwait(true));
            Assert.Equal(b.TargetVersionId, await ProjectVersionAsync(b).ConfigureAwait(true));
        }

        Assert.True(watch.Seen >= 10, $"The watch saw {watch.Seen} ranges.");
        Assert.Empty(watch.Victims);
    }

    /// <summary>2000 rows for each of the two documents, their ids one after another in turn, two cells in each row.</summary>
    private static string AlternatingRowsSql(Scenario a, Scenario b)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY, Ti bigint NOT NULL);
            WITH n AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns x CROSS JOIN sys.all_columns y)
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            OUTPUT inserted.Id, inserted.TableInstanceId INTO @new (Id, Ti)
            SELECT {a.Doc.PeriodKey.Value}, NEXT VALUE FOR doc.TableRowSeq, IIF(n.i % 2 = 0, {a.Doc.TableInstanceId}, {b.Doc.TableInstanceId}),
                   CONCAT(N'W', n.i), IIF(n.i % 2 = 0, {a.Doc.RowDefIds[0]}, {b.Doc.RowDefIds[0]}), 1000 + n.i, 0, 0, SYSUTCDATETIME()
            FROM   n;
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {a.Doc.PeriodKey.Value}, r.Id, c.ColumnDefId, c.TableDefId, 1.5, 0, 0
            FROM   @new r
            JOIN   (VALUES ({a.Doc.TableInstanceId}, {a.Doc.ColumnDefIds[1]}, {a.Doc.TableDefId}),
                           ({a.Doc.TableInstanceId}, {a.Doc.ColumnDefIds[2]}, {a.Doc.TableDefId}),
                           ({b.Doc.TableInstanceId}, {b.Doc.ColumnDefIds[1]}, {b.Doc.TableDefId}),
                           ({b.Doc.TableInstanceId}, {b.Doc.ColumnDefIds[2]}, {b.Doc.TableDefId})) AS c(Ti, ColumnDefId, TableDefId) ON c.Ti = r.Ti;
            """);

    private async Task MoveRangesAsync(Scenario s, IReadOnlyList<int> targetRows, List<MigrationRangeStat> stats, int turnTimeout = 60_000)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await new DocumentVersionMigrationStore(db) { RangeObserver = stats.Add, RangeTurnTimeoutMilliseconds = turnTimeout }
            .ApplyAsync(s.Doc.ProjectId, s.TargetVersionId, OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2), null, null, CancellationToken.None)
            .ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }

    private static Task TakeTurnAsync(SqlConnection connection, string kind, int periodKey)
        => RunAsync(
            connection,
            "BEGIN TRANSACTION; EXEC sys.sp_getapplock @Resource = N'"
            + (kind == "cells" ? DocumentVersionMigrationStore.CellsTurn(periodKey) : DocumentVersionMigrationStore.IndexTurn)
            + "', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;");

    /// <summary>Until a request waits for a lock of <paramref name="connection"/>; a migration that ended first is an error of the test.</summary>
    private static async Task StandsBehindAsync(SqlConnection connection, Task move)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID AND wait_type LIKE N'LCK%'";
        while (Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture) == 0)
        {
            if (move.IsCompleted)
            {
                await move.ConfigureAwait(false);
                Assert.Fail("The migration ended and never waited.");
            }

            Assert.True(DateTime.UtcNow < until, "No range came to wait.");
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static async Task RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
