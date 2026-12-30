using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A range of a migration next to other writers of the same keys: it waits for its turn, and a lost deadlock repeats it.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    private const int TurnRows = 50; // one range
    private const int SmallRange = 100;
    private static readonly TimeSpan[] ShortPauses = [TimeSpan.FromMilliseconds(20)];

    /// <summary>
    /// A second connection makes the range lose a deadlock a given number of times. The range is repeated as a whole, so every value moves
    /// once; when the repeats are used up, the error comes out and nothing has moved.
    /// </summary>
    /// <remarks>
    /// The other connection holds a row that the range asks for after the cells, waits until the range stands behind it and then asks for a
    /// cell that the range has moved. It has the usual priority and has written far less, so by cost the victim would be this connection, as a
    /// person's edit would be: the range is the victim only because it gives way. Rolling back to the savepoint gives the
    /// cell back and keeps the row, so the next attempt comes to the same place. On the last attempt the range has the usual priority, so
    /// the other connection takes the high one to win again.
    /// MUTATION: no repeat in <c>RunRangeAsync</c> - the first two cases are red; repeat without a limit - the third is red; no
    /// <c>DEADLOCK_PRIORITY LOW</c> - the person's side gets the error, red.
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
            $"BEGIN TRANSACTION; UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE {key} Id = {row};").ConfigureAwait(true);

        var log = new RangeLog();
        var application = "ranges-" + Guid.NewGuid().ToString("N");
        var move = MoveRangesAsync(s, targetRows, stats, log: log, application: application, pauses: ShortPauses);
        for (var i = 0; i < times; i++)
        {
            await StandsBehindAsync(other, move).ConfigureAwait(true);
            if (i == DocumentVersionMigrationStore.RangeDeadlockRepeats)
            {
                await RunAsync(other, "SET DEADLOCK_PRIORITY HIGH").ConfigureAwait(true);
            }

            await RunAsync(
                other,
                $"SAVE TRANSACTION beforeCell; UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE {key} TableRowId = {row}; ROLLBACK TRANSACTION beforeCell;")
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
            var lost = await Assert.ThrowsAsync<SqlException>(() => move.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(true);
            Assert.Equal(1205, lost.Number);
            await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        }

        Assert.Equal(times, watch.Victims.Count);
        var priorities = await PrioritiesAsync(application).ConfigureAwait(true);
        Assert.NotEmpty(priorities);
        Assert.All(priorities, p => Assert.Equal("0", p)); // after an error too
        Assert.Equal(moves ? times : times - 1, log.Lines.Count(l => l.Contains("lost a deadlock (error 1205) and is repeated", StringComparison.Ordinal)));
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
    /// <remarks>MUTATION: the wait for the turn without <c>@LockTimeout</c> - the migration never ends, red by the time limit;
    /// no turn at all - nobody waits, red; its answer not read - no warning, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_that_gets_no_turn_goes_on_without_it()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await TakeTurnAsync(other, "cells", s.Doc.PeriodKey.Value).ConfigureAwait(true);

        var log = new RangeLog();
        var move = MoveRangesAsync(s, targetRows, [], turnTimeout: 3_000, log: log);
        await StandsBehindAsync(other, move).ConfigureAwait(true);
        await move.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);

        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
        var warning = Assert.Single(log.Lines, l => l.Contains("went on without its turn", StringComparison.Ordinal));
        Assert.Contains("(cells)", warning, StringComparison.Ordinal);
        Assert.Contains("the wait timed out (sp_getapplock -1)", warning, StringComparison.Ordinal);
        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
    }

    /// <summary>Two migrations at once over rows that alternate: both end, and neither ever loses a deadlock to the other.</summary>
    /// <remarks>
    /// The number of victims is asserted, not only the end: the repeat of a range would hide them. The small ranges keep locks of
    /// keys; one of more than about 400 rows takes the whole table (lock escalation, see <c>DefaultRangeRows</c>), so the size of the product is a case too. The three steps are those of the application: <c>ApplyAsync</c> keeps its
    /// transaction open over all ranges, and the second migration would wait for it before its first range.
    /// MUTATION: no <c>RangeTurnSql</c> at the start of the command - victims, red.
    /// </remarks>
    [Theory]
    [InlineData(SmallRange, 2_000, 3)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeRows, 11_000, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task Two_migrations_over_alternating_rows_never_meet_in_a_deadlock(int rangeRows, int rowsOfEach, int rounds)
    {
        using var watch = new SqlDeadlockWatch("DECLARE @removedRows");
        for (var round = 0; round < rounds; round++)
        {
            var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
            var (b, rowsB) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
            await using (var connection = await OpenAsync().ConfigureAwait(true))
            {
                await RunAsync(connection, AlternatingRowsSql(a, b, rowsOfEach)).ConfigureAwait(true);
            }

            var before = (await AggregatesAsync(a).ConfigureAwait(true), await AggregatesAsync(b).ConfigureAwait(true));
            await Task.WhenAll(
                Task.Run(() => MoveInStepsAsync(a, rowsA, rangeRows)), Task.Run(() => MoveInStepsAsync(b, rowsB, rangeRows))).ConfigureAwait(true);

            Assert.Equal(before, (await AggregatesAsync(a).ConfigureAwait(true), await AggregatesAsync(b).ConfigureAwait(true)));
            Assert.Equal(a.TargetVersionId, await ProjectVersionAsync(a).ConfigureAwait(true));
            Assert.Equal(b.TargetVersionId, await ProjectVersionAsync(b).ConfigureAwait(true));
        }

        Assert.True(watch.Seen >= rounds * 2 * (rowsOfEach / rangeRows), $"The watch saw {watch.Seen} ranges.");
        Assert.Empty(watch.Victims);
    }

    /// <summary>Rows for each of the two documents, their ids one after another in turn, two cells in each row.</summary>
    private static string AlternatingRowsSql(Scenario a, Scenario b, int rowsOfEach)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY, Ti bigint NOT NULL);
            WITH n AS (SELECT TOP ({rowsOfEach * 2}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns x CROSS JOIN sys.all_columns y)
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

    /// <summary>Only a finished range extends the lease, so a range that is repeated takes it anew: the waits do not add up.</summary>
    /// <remarks>MUTATION: no <c>ClaimLeaseAsync</c> before the next attempt - the lease is the shortened one, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_that_is_repeated_has_its_whole_lease_again()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2);
        var row = await ScalarAsync(
            "SELECT CAST(MAX(Id) AS int) FROM doc.TableRow WHERE PeriodKey = @pk AND TableInstanceId = @ti", s).ConfigureAwait(true);
        var key = string.Create(CultureInfo.InvariantCulture, $"PeriodKey = {s.Doc.PeriodKey.Value} AND");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var store = new DocumentVersionMigrationStore(db);
        await using (var begin = await db.Database.BeginTransactionAsync().ConfigureAwait(true))
        {
            await store.BeginMigrationAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);
            await begin.CommitAsync().ConfigureAwait(true);
        }

        await using var other = await OpenAsync().ConfigureAwait(true);
        await RunAsync(
            other,
            $"BEGIN TRANSACTION; UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE {key} Id = {row};")
            .ConfigureAwait(true);
        var move = Task.Run(() => store.MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None));
        await StandsBehindAsync(other, move).ConfigureAwait(true);
        await using (var third = await OpenAsync().ConfigureAwait(true))
        {
            // As if the range had already waited nine minutes of its ten.
            await RunAsync(third, string.Create(CultureInfo.InvariantCulture, $"""
                UPDATE doc.Project
                SET    ExternalSettingsJson = JSON_MODIFY(ExternalSettingsJson, '$.leaseUntil',
                           CONVERT(varchar(30), DATEADD(MINUTE, 1, SYSUTCDATETIME()), 126))
                WHERE  Id = {s.Doc.ProjectId};
                """)).ConfigureAwait(true);
        }

        await RunAsync(
            other, $"SAVE TRANSACTION beforeCell; UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE {key} TableRowId = {row}; ROLLBACK TRANSACTION beforeCell;")
            .ConfigureAwait(true);
        await StandsBehindAsync(other, move).ConfigureAwait(true);

        await using var read = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var left = await read.Database.SqlQuery<int>(
            $"""
             SELECT DATEDIFF(SECOND, SYSUTCDATETIME(), CAST(JSON_VALUE(ExternalSettingsJson, '$.leaseUntil') AS datetime2)) AS Value
             FROM doc.Project WHERE Id = {s.Doc.ProjectId}
             """).SingleAsync().ConfigureAwait(true);
        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        await move.ConfigureAwait(true);
        await using (var finish = await db.Database.BeginTransactionAsync().ConfigureAwait(true))
        {
            await store.CompleteAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, null, CancellationToken.None).ConfigureAwait(true);
            await finish.CommitAsync().ConfigureAwait(true);
        }

        Assert.InRange(left, (DocumentVersionMigrationStore.LeaseMinutes - 2) * 60, DocumentVersionMigrationStore.LeaseMinutes * 60);
        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));
    }

    /// <summary>The connection of the ranges goes back to the pool with the usual priority: the next request on it is a person's.</summary>
    /// <remarks>MUTATION: the priority set on the connection, not in the command of the range - a session with -5 is left in the pool, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_leaves_the_usual_priority_on_its_connection()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var application = "ranges-" + Guid.NewGuid().ToString("N");
        var during = new List<string>();
        var stats = new List<MigrationRangeStat>();
        await using var other = await OpenAsync().ConfigureAwait(true);
        await TakeTurnAsync(other, "index", s.Doc.PeriodKey.Value).ConfigureAwait(true);
        var move = MoveRangesAsync(s, targetRows, stats, application: application);
        await StandsBehindAsync(other, move).ConfigureAwait(true);
        during.AddRange(await PrioritiesAsync(application).ConfigureAwait(true));
        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        await move.ConfigureAwait(true);

        Assert.Contains("-5", during); // low while a range is at work
        var after = await PrioritiesAsync(application).ConfigureAwait(true);
        Assert.True(after.Count >= 2, "The connections of the migration are not in the pool any more.");
        Assert.All(after, p => Assert.Equal("0", p));
    }

    private async Task<List<string>> PrioritiesAsync(string application)
    {
        await using var connection = await OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(deadlock_priority AS nvarchar(10)) FROM sys.dm_exec_sessions WHERE program_name = @name";
        command.Parameters.Add(new SqlParameter("@name", application));
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            found.Add(reader.GetString(0));
        }

        return found;
    }

    private sealed class RangeLog : ILogger<DocumentVersionMigrationStore>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception));
    }

    private async Task MoveRangesAsync(Scenario s, IReadOnlyList<int> targetRows, List<MigrationRangeStat> stats, int turnTimeout = 60_000, RangeLog? log = null, string? application = null, IReadOnlyList<TimeSpan>? pauses = null)
    {
        var connectionString = application is null
            ? sql.ConnectionString
            : new SqlConnectionStringBuilder(sql.ConnectionString) { ApplicationName = application }.ConnectionString;
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await new DocumentVersionMigrationStore(db, log) { RangeObserver = stats.Add, RangeTurnTimeoutMilliseconds = turnTimeout, RangeRepeatPauses = pauses ?? ShortPauses }
            .ApplyAsync(s.Doc.ProjectId, s.TargetVersionId, OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2), null, null, CancellationToken.None)
            .ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>The three steps of the application; the answer is how long the ranges took, ms.</summary>
    private async Task<long> MoveInStepsAsync(Scenario s, IReadOnlyList<int> targetRows, int rangeRows)
    {
        var plan = OnlyLabelsPlan(s, targetRows, (TurnRows * 3L) + 2);
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var store = new DocumentVersionMigrationStore(db) { RangeRows = rangeRows };
        await using (var begin = await db.Database.BeginTransactionAsync().ConfigureAwait(false))
        {
            await store.BeginMigrationAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(false);
            await begin.CommitAsync().ConfigureAwait(false);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await store.MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(false);
        var took = watch.ElapsedMilliseconds;
        await using var finish = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await store.CompleteAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, null, CancellationToken.None).ConfigureAwait(false);
        await finish.CommitAsync().ConfigureAwait(false);
        return took;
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
        // Not pooled: a test that fails half way must not leave its open transaction to the next one.
        var connection = new SqlConnection(new SqlConnectionStringBuilder(sql.ConnectionString) { Pooling = false }.ConnectionString);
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
