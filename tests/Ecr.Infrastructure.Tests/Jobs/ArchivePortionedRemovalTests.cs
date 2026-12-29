// tests/Ecr.Infrastructure.Tests/Jobs/ArchivePortionedRemovalTests.cs
using System.Diagnostics;
using System.Globalization;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// H04: the archive is the answer first, then the live results leave in small transactions. A stop at any point leaves one full set of numbers.
/// </summary>
/// <remarks>Months of 2042: no other test of the project uses them.</remarks>
[Collection("SqlServer")]
public sealed class ArchivePortionedRemovalTests(SqlServerFixture sql)
{
    private const int LongPeriod = 204201;
    private const int StopPeriod = 204202;
    private const int JournalPeriod = 204203;
    private const int ReturnPeriod = 204204;
    private const int SwitchPeriod = 204205;
    private const int BusyPeriod = 204206;
    private const int FirstRunPeriod = 204207;
    private const int BackPeriod = 204208;
    private const int CutPeriod = 204209;

    /// <summary>More locks than this in one statement and SQL Server locks the whole table.</summary>
    private const int EscalationThreshold = 5000;

    private const int StopError = 50996;

    /// <summary>The delay is in the first removal: whoever waits for the removal of the results waits at least that long.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task Removal_goes_in_small_transactions_and_a_reader_of_documents_does_not_wait_for_it()
    {
        const int extra = 12_000;
        var (doc, seed) = await ArrangeAsync(LongPeriod, extra);
        var report = await ReportAsync(doc);
        await ExecuteAsync("""
            DROP TABLE IF EXISTS dbo.H04Removal;
            CREATE TABLE dbo.H04Removal (Tx bigint NOT NULL, Removed int NOT NULL);
            """);
        await ExecuteAsync($"""
            CREATE TRIGGER calc.TR_H04Removal ON calc.CalculationResult AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @n int = (SELECT COUNT(*) FROM deleted WHERE PeriodKey = {LongPeriod});
                IF @n = 0 RETURN;
                IF NOT EXISTS (SELECT 1 FROM dbo.H04Removal) WAITFOR DELAY '00:00:06';
                INSERT INTO dbo.H04Removal (Tx, Removed) VALUES (CURRENT_TRANSACTION_ID(), @n);
            END
            """);
        try
        {
            using var stop = new CancellationTokenSource();
            var reading = LongestAsync("SELECT COUNT(*) FROM (SELECT TOP (10) Id FROM doc.TableRow) AS r", stop.Token);
            await ArchiveAsync(doc.ProjectId, LongPeriod);
            await stop.CancelAsync();
            var longest = await reading;

            var largest = await ScalarAsync<int>("SELECT MAX(s.N) FROM (SELECT SUM(Removed) AS N FROM dbo.H04Removal GROUP BY Tx) AS s");
            Assert.Equal(extra + 2, await ScalarAsync<int>("SELECT SUM(Removed) FROM dbo.H04Removal"));
            Assert.True(
                largest < EscalationThreshold && longest < TimeSpan.FromSeconds(5),
                $"rows in one transaction: {largest}; longest wait of a reader: {longest.TotalSeconds:F1} s");
            Assert.Equal(0, await LiveCountAsync(seed));
            Assert.Equal(report, await ReportAsync(doc));
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER IF EXISTS calc.TR_H04Removal; DROP TABLE IF EXISTS dbo.H04Removal;");
            await RestoreAsync(doc.ProjectId, LongPeriod);
        }
    }

    /// <summary>The first run stops at its second portion, then one more portion each time: every state between two commits is looked at.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task A_stop_between_any_two_commits_leaves_the_same_numbers_and_the_next_run_goes_on()
    {
        const int extra = 7_000;
        var (doc, seed) = await ArrangeAsync(StopPeriod, extra);
        var live = await LiveAsync(doc);
        var report = await ReportAsync(doc);
        var returned = false;
        await StopAtRemovalAsync(StopPeriod, 2);
        try
        {
            // The removal is stopped, the archive is not: the year is read from there.
            await ArchiveAsync(doc.ProjectId, StopPeriod);
            await AssertArchivedAsync(doc, StopPeriod, extra + 2, report);
            var left = await LiveCountAsync(seed);
            Assert.InRange(left, 1, extra + 1);

            // The rows that wait for their removal have lost their tables, and that is no finding of the nightly check.
            await using (var db = sql.CreateContext())
            {
                var outcomes = await new DataIntegrityInvariantChecks(db, DateTime.UtcNow).RunAllAsync(100, CancellationToken.None, projectId: doc.ProjectId);
                Assert.DoesNotContain(outcomes.SelectMany(o => o.Findings), f => f.RuleCode == DataIntegrityInvariantChecks.OrphanCurrentResultRule);
            }

            for (var turn = 0; left > 0; turn++)
            {
                Assert.True(turn < 20, "the removal does not go on");
                await StopAtRemovalAsync(StopPeriod, 2);
                try
                {
                    await RemoveAsync(StopPeriod);
                }
                catch (SqlException stopped) when (stopped.Number == StopError)
                {
                    // Expected until the last portion.
                }

                var now = await LiveCountAsync(seed);
                Assert.True(now < left, $"nothing was removed: {left} -> {now}");
                left = now;
                await AssertArchivedAsync(doc, StopPeriod, extra + 2, report);
            }

            await ClearStopAsync();
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            await RemoveAsync(StopPeriod);
            await RemoveAsync(StopPeriod);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));

            await RestoreAsync(doc.ProjectId, StopPeriod);
            returned = true;
            Assert.Equal(live, await LiveAsync(doc));
            Assert.Equal(report, await ReportAsync(doc));
        }
        finally
        {
            await ClearStopAsync();
            if (!returned)
            {
                await RestoreAsync(doc.ProjectId, StopPeriod);
            }
        }
    }

    /// <summary>Half of the live rows are gone, the year is wanted back: each row comes back once.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task A_return_in_the_middle_of_the_removal_gives_every_row_back_once()
    {
        const int extra = 5_000;
        var (doc, seed) = await ArrangeAsync(ReturnPeriod, extra);
        var live = await LiveAsync(doc);
        var report = await ReportAsync(doc);
        await StopAtRemovalAsync(ReturnPeriod, 2);
        try
        {
            await ArchiveAsync(doc.ProjectId, ReturnPeriod);
            Assert.InRange(await LiveCountAsync(seed), 1, extra + 1);
        }
        finally
        {
            await ClearStopAsync();
            await RestoreAsync(doc.ProjectId, ReturnPeriod);
        }

        Assert.Equal(live, await LiveAsync(doc));
        Assert.Equal(report, await ReportAsync(doc));
        Assert.Equal(0, await CountAsync("arc.CalculationResult", ReturnPeriod));
        Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", ReturnPeriod));
    }

    /// <summary>The way back: whoever writes results of another month does not wait until a big month is back. The delay is in the first insert.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task Results_come_back_in_small_transactions_and_a_writer_of_another_month_does_not_wait()
    {
        const int extra = 12_000;
        var (doc, _) = await ArrangeAsync(BackPeriod, extra);
        var live = await LiveAsync(doc);
        var report = await ReportAsync(doc);
        await ArchiveAsync(doc.ProjectId, BackPeriod);
        var returned = false;
        await ExecuteAsync("""
            DROP TABLE IF EXISTS dbo.H04Back;
            CREATE TABLE dbo.H04Back (Tx bigint NOT NULL, Added int NOT NULL);
            """);
        await ExecuteAsync($"""
            CREATE TRIGGER calc.TR_H04Back ON calc.CalculationResult AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @n int = (SELECT COUNT(*) FROM inserted WHERE PeriodKey = {BackPeriod});
                IF @n = 0 RETURN;
                IF NOT EXISTS (SELECT 1 FROM dbo.H04Back) WAITFOR DELAY '00:00:06';
                INSERT INTO dbo.H04Back (Tx, Added) VALUES (CURRENT_TRANSACTION_ID(), @n);
            END
            """);
        try
        {
            using var stop = new CancellationTokenSource();
            var writing = LongestAsync($"UPDATE calc.CalculationResult SET Value = Value WHERE PeriodKey = {LongPeriod} AND Id = -1;", stop.Token);
            await RestoreAsync(doc.ProjectId, BackPeriod);
            returned = true;
            await stop.CancelAsync();
            var longest = await writing;

            var largest = await ScalarAsync<int>("SELECT MAX(s.N) FROM (SELECT SUM(Added) AS N FROM dbo.H04Back GROUP BY Tx) AS s");
            Assert.Equal(extra + 2, await ScalarAsync<int>("SELECT SUM(Added) FROM dbo.H04Back"));
            Assert.True(
                largest < EscalationThreshold && longest < TimeSpan.FromSeconds(5),
                $"rows in one transaction: {largest}; longest wait of a writer: {longest.TotalSeconds:F1} s");
            Assert.Equal(live, await LiveAsync(doc));
            Assert.Equal(report, await ReportAsync(doc));
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER IF EXISTS calc.TR_H04Back; DROP TABLE IF EXISTS dbo.H04Back;");
            if (!returned)
            {
                await RestoreAsync(doc.ProjectId, BackPeriod);
            }
        }
    }

    /// <summary>
    /// The return is cut off between two portions and nothing cleans up after it (the caller is gone). The archive is still the answer, and the
    /// next return adds only what is missing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task A_return_cut_off_between_two_portions_leaves_the_same_numbers_and_the_next_one_goes_on()
    {
        const int extra = 5_000;
        var (doc, seed) = await ArrangeAsync(CutPeriod, extra);
        var live = await LiveAsync(doc);
        var report = await ReportAsync(doc);
        await ArchiveAsync(doc.ProjectId, CutPeriod);
        await ClearStopAsync();
        await ExecuteAsync("CREATE SEQUENCE dbo.H04Turn AS int START WITH 1;");
        await ExecuteAsync($"""
            CREATE TRIGGER calc.TR_H04Stop ON calc.CalculationResult AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF NOT EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {CutPeriod}) RETURN;
                DECLARE @turn int = NEXT VALUE FOR dbo.H04Turn;
                IF @turn = 2 WAITFOR DELAY '00:02:00';
            END
            """);
        try
        {
            await using (var caller = new SqlConnection(sql.ConnectionString + ";Pooling=false"))
            {
                await caller.OpenAsync();
                await using var command = caller.CreateCommand();
                command.CommandText = $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {CutPeriod}, @ToPeriodKey = {CutPeriod};";
                command.CommandTimeout = 300;
                using var cut = new CancellationTokenSource();
                var returning = command.ExecuteNonQueryAsync(cut.Token);
                while (!returning.IsCompleted && await LiveCountAsync(seed) == 0)
                {
                    await Task.Delay(50);
                }

                await cut.CancelAsync();
                Assert.NotNull(await Record.ExceptionAsync(() => returning));
            }

            Assert.InRange(await LiveCountAsync(seed), 1, extra + 1);
            Assert.Equal(extra + 2, await CountAsync("arc.CalculationResult", CutPeriod));
            Assert.Equal(report, await ReportAsync(doc));
        }
        finally
        {
            await ClearStopAsync();
            await RestoreAsync(doc.ProjectId, CutPeriod);
            await ExecuteAsync($"UPDATE itg.ArchiveRun SET Status = N'Failed' WHERE ProjectId = {doc.ProjectId} AND Status = N'Running';");
        }

        Assert.Equal(live, await LiveAsync(doc));
        Assert.Equal(report, await ReportAsync(doc));
        Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", CutPeriod));
    }

    /// <summary>
    /// Readers of cells choose the side by the last completed run of the journal, so it changes together with the data, there and back.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task The_journal_and_the_data_change_sides_in_one_commit()
    {
        var (doc, _) = await ArrangeAsync(JournalPeriod, 0);
        try
        {
            await StopAtCompletionAsync(JournalPeriod);
            await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, JournalPeriod));
            Assert.Equal(2, await CellsByJournalAsync(doc, JournalPeriod));
            Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", JournalPeriod));

            await ClearStopAsync();
            await ArchiveAsync(doc.ProjectId, JournalPeriod);
            Assert.Equal(2, await CellsByJournalAsync(doc, JournalPeriod));

            // The wait before the removal counts from the end of the transfer, not from the time before its long comparison.
            Assert.Equal(1, await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CalcSnapshotPeriod AS m JOIN itg.ArchiveRun AS r ON r.Id = m.ArchiveRunId AND r.FinishedAt = m.TakenAt WHERE m.PeriodKey = {JournalPeriod}"));

            await StopAtCompletionAsync(JournalPeriod);
            await Assert.ThrowsAsync<SqlException>(() => RestoreAsync(doc.ProjectId, JournalPeriod));
            Assert.Equal(2, await CellsByJournalAsync(doc, JournalPeriod));
        }
        finally
        {
            await ClearStopAsync();
            await RestoreAsync(doc.ProjectId, JournalPeriod);
        }

        Assert.Equal(2, await CellsByJournalAsync(doc, JournalPeriod));
        Assert.Equal(0, await ScalarAsync<int>($"SELECT CAST(IsArchiving AS int) FROM doc.Project WHERE Id = {doc.ProjectId}"));
    }

    /// <summary>Another run became the current one after the copy: its numbers would be hidden behind the old ones.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task A_run_that_became_current_after_the_copy_stops_the_transfer()
    {
        var (doc, seed) = await ArrangeAsync(SwitchPeriod, 0);
        await ExecuteAsync($"""
            CREATE TRIGGER arc.TR_H04Switch ON arc.CalcSnapshotPeriod AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF NOT EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {SwitchPeriod}) RETURN;
                UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {seed.CurrentRunId};
                UPDATE calc.CalculationRun SET Status = N'Current' WHERE Id = {seed.OldRunId};
            END
            """);
        try
        {
            var refused = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, SwitchPeriod));
            Assert.Equal(50019, refused.Number);
            Assert.Equal(2, await CountAsync("doc.CellValue", SwitchPeriod));
            Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", SwitchPeriod));
            Assert.Equal(2, await LiveCountAsync(seed));
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER IF EXISTS arc.TR_H04Switch;");
            await RestoreAsync(doc.ProjectId, SwitchPeriod);
        }
    }

    /// <summary>
    /// A first current run (there was none on its axis, so no row of the snapshot stands for it) cannot be committed between the check and the
    /// mark: it would be hidden behind the archive. It waits for the end of the transfer.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task A_first_run_cannot_become_current_between_the_check_and_the_mark()
    {
        var (doc, seed) = await ArrangeAsync(FirstRunPeriod, 0);
        await ExecuteAsync($"""
            CREATE TRIGGER itg.TR_H04Pause ON itg.ArchiveRun AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE FromPeriodKey = {FirstRunPeriod} AND Direction = N'ToArchive' AND Status = N'Completed')
                    EXEC sp_getapplock @Resource = N'h04.pause', @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 120000;
            END
            """);
        var transfer = Task.CompletedTask;
        try
        {
            await using (var gate = new SqlConnection(sql.ConnectionString + ";Pooling=false"))
            {
                await gate.OpenAsync();
                await using var hold = gate.CreateCommand();
                hold.CommandText = "EXEC sp_getapplock @Resource = N'h04.pause', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;";
                await hold.ExecuteNonQueryAsync();

                transfer = ArchiveAsync(doc.ProjectId, FirstRunPeriod);
                while (!transfer.IsCompleted && await ScalarAsync<int>(
                    "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID() AND resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_description LIKE '%h04.pause%'") == 0)
                {
                    await Task.Delay(100);
                }

                Assert.False(transfer.IsCompleted, "The transfer did not stop before its commit.");
                var waited = await Record.ExceptionAsync(() => ExecuteAsync(
                    $"SET LOCK_TIMEOUT 3000; UPDATE calc.CalculationRun SET Status = N'Current', DocumentId = NULL WHERE Id = {seed.OldRunId};"));
                Assert.Equal(1222, Assert.IsType<SqlException>(waited).Number);
            }

            await transfer;
            Assert.Equal(1, await CountAsync("arc.CalcSnapshotPeriod", FirstRunPeriod));
        }
        finally
        {
            // The gate is open by now: the transfer ends first, or the way back would be refused and hide what went wrong.
            _ = await Record.ExceptionAsync(() => transfer);
            await ExecuteAsync("DROP TRIGGER IF EXISTS itg.TR_H04Pause;");
            await RestoreAsync(doc.ProjectId, FirstRunPeriod);
        }
    }

    /// <summary>
    /// Another session transfers, returns or removes: the second transfer would clear the archive after the first emptied the source.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H04")]
    public async Task Of_two_at_once_the_second_is_refused_and_nothing_is_changed()
    {
        var (doc, seed) = await ArrangeAsync(BusyPeriod, 0);
        try
        {
            await using (var other = new SqlConnection(sql.ConnectionString + ";Pooling=false"))
            {
                await other.OpenAsync();
                await using var hold = other.CreateCommand();
                hold.CommandText = "EXEC sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;";
                await hold.ExecuteNonQueryAsync();

                Assert.Equal(50025, (await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, BusyPeriod))).Number);
                Assert.Equal(50025, (await Assert.ThrowsAsync<SqlException>(() => RestoreAsync(doc.ProjectId, BusyPeriod))).Number);
                Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM itg.ArchiveRun WHERE ProjectId = {doc.ProjectId}"));
                Assert.Equal(0, await ScalarAsync<int>($"SELECT CAST(IsArchiving AS int) FROM doc.Project WHERE Id = {doc.ProjectId}"));
                Assert.Equal(2, await CountAsync("doc.CellValue", BusyPeriod));
            }

            // The other session has ended: its lock went with it.
            await ExecuteAsync($"EXEC arc.usp_ArchiveYear {doc.ProjectId}, {BusyPeriod}, {BusyPeriod}, @RemoveResults = 0, @PartOfYear = 1;");
            Assert.Equal(2, await LiveCountAsync(seed));
            await RemoveAsync(BusyPeriod);
            Assert.Equal(0, await LiveCountAsync(seed));
        }
        finally
        {
            await RestoreAsync(doc.ProjectId, BusyPeriod);
        }

        // Every way out gives the lock back, also on the connections of the pool.
        Assert.Equal(1, await ScalarAsync<int>("SELECT APPLOCK_TEST('public', 'arc.transfer', 'Exclusive', 'Session')"));
    }

    private async Task AssertArchivedAsync(TestDocument doc, int period, int results, string report)
    {
        Assert.Equal("Completed", await ScalarAsync<string>(
            $"SELECT TOP (1) Status FROM itg.ArchiveRun WHERE ProjectId = {doc.ProjectId} ORDER BY StartedAt DESC, Id DESC"));
        Assert.Equal(0, await ScalarAsync<int>($"SELECT CAST(IsArchiving AS int) FROM doc.Project WHERE Id = {doc.ProjectId}"));
        Assert.Equal(1, await CountAsync("arc.CalcSnapshotPeriod", period));
        Assert.Equal(results, await ScalarAsync<int>($"""
            SELECT COUNT(*) FROM arc.v_CalcResultEff AS e JOIN arc.v_CalcRunEff AS r ON r.Id = e.CalculationRunId AND r.Status = N'Current'
             WHERE e.PeriodKey = {period} AND e.DocumentId = {doc.DocumentId}
            """));
        Assert.Equal(report, await ReportAsync(doc));
        Assert.Equal(2, await CellsByJournalAsync(doc, period));
    }

    /// <summary>The cells of the month from the side that the last completed run names.</summary>
    private Task<int> CellsByJournalAsync(TestDocument doc, int period)
        => ScalarAsync<int>($"""
            IF N'ToArchive' = (SELECT TOP (1) Direction FROM itg.ArchiveRun WHERE ProjectId = {doc.ProjectId} AND Status = N'Completed'
                                  AND FromPeriodKey <= {period} AND ToPeriodKey >= {period} ORDER BY StartedAt DESC, Id DESC)
                SELECT COUNT(*) FROM arc.CellValue AS c JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE c.PeriodKey = {period} AND r.TableInstanceId = {doc.TableInstanceId};
            ELSE
                SELECT COUNT(*) FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE c.PeriodKey = {period} AND r.TableInstanceId = {doc.TableInstanceId};
            """);

    /// <summary>The longest read of a document table while the token is not cancelled.</summary>
    private async Task<TimeSpan> LongestAsync(string statement, CancellationToken stop)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        var longest = TimeSpan.Zero;
        while (!stop.IsCancellationRequested)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.CommandTimeout = 300;
            var watch = Stopwatch.StartNew();
            _ = await command.ExecuteScalarAsync(CancellationToken.None);
            longest = watch.Elapsed > longest ? watch.Elapsed : longest;
            await Task.Delay(50, CancellationToken.None);
        }

        return longest;
    }

    /// <summary>The <paramref name="turn"/>-th removal of the month from now on fails, with its transaction.</summary>
    private async Task StopAtRemovalAsync(int period, int turn)
    {
        await ClearStopAsync();
        await ExecuteAsync("CREATE SEQUENCE dbo.H04Turn AS int START WITH 1;");
        await ExecuteAsync($"""
            CREATE TRIGGER calc.TR_H04Stop ON calc.CalculationResult AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                IF NOT EXISTS (SELECT 1 FROM deleted WHERE PeriodKey = {period}) RETURN;
                DECLARE @turn int = NEXT VALUE FOR dbo.H04Turn;
                IF @turn >= {turn} THROW {StopError}, N'The removal is stopped by the test.', 1;
            END
            """);
    }

    private async Task StopAtCompletionAsync(int period)
    {
        await ClearStopAsync();
        await ExecuteAsync($"""
            CREATE TRIGGER itg.TR_H04Stop ON itg.ArchiveRun AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE FromPeriodKey = {period} AND Status = N'Completed')
                    THROW {StopError}, N'The completion is stopped by the test.', 1;
            END
            """);
    }

    private Task ClearStopAsync()
        => ExecuteAsync("""
            DROP TRIGGER IF EXISTS calc.TR_H04Stop;
            DROP TRIGGER IF EXISTS itg.TR_H04Stop;
            DROP SEQUENCE IF EXISTS dbo.H04Turn;
            """);

    private async Task<(TestDocument Doc, CalcSnapshotSeed Seed)> ArrangeAsync(int period, int extraResults)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: 2, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0),
                   ({period}, {doc.RowIds[1]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 20.25, 0, 0);
            """);
        var seed = await CalcSnapshotSeed.CreateAsync(sql, doc);
        if (extraResults > 0)
        {
            await ExecuteAsync($"""
                SELECT TOP ({extraResults}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i INTO #n
                  FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
                SELECT TOP (1) * INTO #r FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId} ORDER BY Id;
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.CalculationRunId, r.MethodologyVersionId, r.PeriodKey, r.DocumentId,
                       CONCAT(N'X', n.i), r.OutputCode, CAST(n.i AS decimal(34,16)) / 8, r.UnitId, r.TableInstanceId
                  FROM #n AS n CROSS JOIN #r AS r;
                """);
        }

        return (doc, seed);
    }

    /// <summary>Count, sum and hash of the rows that a report shows.</summary>
    private Task<string> ReportAsync(TestDocument doc)
        => ScalarAsync<string>($"""
            SELECT CONCAT(COUNT(*), N'|', SUM(Value), N'|', CHECKSUM_AGG(BINARY_CHECKSUM(SourceRowKey, OutputCode, Value)))
              FROM rpt.v_CalculationResult WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId}
            """);

    /// <summary>The live rows of the document as they are, with their keys.</summary>
    private Task<string> LiveAsync(TestDocument doc)
        => ScalarAsync<string>($"""
            SELECT CONCAT(COUNT(*), N'|', SUM(Value), N'|', CHECKSUM_AGG(BINARY_CHECKSUM(Id, CalculationRunId, SourceRowKey, OutputCode, Value)))
              FROM calc.CalculationResult WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId}
            """);

    private Task<int> LiveCountAsync(CalcSnapshotSeed seed)
        => ScalarAsync<int>($"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}");

    private Task<int> CountAsync(string table, int period)
        => ScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE PeriodKey = {period}");

    private async Task ArchiveAsync(int projectId, int period)
    {
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {period});
            """);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
    }

    private Task RestoreAsync(int projectId, int period)
        => ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");

    private Task RemoveAsync(int period)
        => ExecuteAsync($"EXEC arc.usp_PurgeArchivedCalcResults @FromPeriodKey = {period}, @ToPeriodKey = {period};");

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }
}
