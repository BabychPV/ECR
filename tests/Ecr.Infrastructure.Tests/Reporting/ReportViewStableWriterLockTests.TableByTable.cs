// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewStableWriterLockTests.TableByTable.cs
using System.Diagnostics;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F41: the stable views of a template are replaced table by table. A reader waits for one table at most; a table whose readers do not let go
/// keeps its old views and only it waits for the next run; the lock of the template is free again however the run ends.
/// </summary>
public sealed partial class ReportViewStableWriterLockTests
{
    private sealed record Sheets(int TemplateId, int V1, int V2, string A, string B, string C);

    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task A_reader_of_a_finished_table_does_not_wait_for_the_others()
    {
        var s = await SheetsAsync();
        await using var reader = await LongReader.OnAsync(_sql.ConnectionString, s.B);
        await using var run = await OpenAsync();
        var text = $"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 0, @DdlLockTimeoutMs = 20000";
        var refused = Assert.ThrowsAsync<SqlException>(() => DrainAsync(run, text));
        await LongReader.WaitForAsync(_sql.ConnectionString, run.ServerProcessId, "LCK_M_SCH_M");

        // The run stands at the second table: the first one is new and open.
        await using (var other = await OpenAsync())
        await using (var select = new SqlCommand($"SELECT COUNT(*) FROM rpt.[{s.A}]", other) { CommandTimeout = 10 })
        {
            Assert.Equal(0, (int)(await select.ExecuteScalarAsync())!);
        }

        Assert.True(await KnowsVersionAsync(s.A, "2"));
        Assert.Equal(ReportViewGenerator.BlockedError, (await refused).Number);
    }

    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task A_long_reader_keeps_its_table_old_and_the_next_run_makes_only_that_one()
    {
        var s = await SheetsAsync();
        var status = new ReportViewStatus();
        await using (await LongReader.OnAsync(_sql.ConnectionString, s.B))
        {
            await using var db = _sql.CreateContext();
            var later = await Assert.ThrowsAsync<JobDeferredException>(
                () => new ReportViewGenerator(db, status).GenerateStableViewsAsync(s.TemplateId, s.V2, CancellationToken.None));
            Assert.Equal(ReportViewGenerator.BlockedRetryDelay, later.Delay);
            Assert.Contains("2 of 3 tables have the new views", later.Message, StringComparison.Ordinal);
        }

        var waits = Assert.Single(status.Snapshot());
        Assert.Equal(ReportViewGenerator.BlockedError, waits.Code);
        Assert.Contains("rpt." + s.B, waits.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rpt." + s.A, waits.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rpt." + s.C, waits.Message, StringComparison.Ordinal);
        Assert.Equal((true, false, true), (await KnowsVersionAsync(s.A, "2"), await KnowsVersionAsync(s.B, "2"), await KnowsVersionAsync(s.C, "2")));

        var rows = await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1");
        Assert.Equal([(s.A, "Skipped"), (s.B, "Altered"), (s.C, "Skipped")], rows.Select(r => (r.View, r.Action)));
        Assert.True(await KnowsVersionAsync(s.B, "2"));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM rpt.ViewFingerprint WHERE Kind IN ('T', 'W')"));   // marks of an unfinished template only

        // And with everything done a run changes nothing at all.
        Assert.All(await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1"), r => Assert.Equal("Skipped", r.Action));
        Assert.All(await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 0"), r => Assert.Equal("Unchanged", r.Action));
    }

    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task The_run_over_all_goes_on_behind_a_held_table_and_repeats_only_it()
    {
        var s = await SheetsAsync();
        var last = await ArrangeAsync();   // a template after the held one
        await PublishAsync(last.V2);
        await using (await LongReader.OnAsync(_sql.ConnectionString, s.B))
        {
            var rows = await RunAsync("EXEC rpt.usp_GenerateStableViews NULL, 0, 1, @DdlLockTimeoutMs = 1000");
            var blocked = Assert.Single(rows, r => r.Action == "Blocked");
            Assert.Contains("rpt." + s.B, blocked.Warning, StringComparison.Ordinal);
            Assert.Contains(rows, r => r.View == s.C && r.Action == "Altered");
            Assert.Contains(rows, r => r.View == last.Stable && r.Action == "Altered");
        }

        var next = await RunAsync("EXEC rpt.usp_GenerateStableViews NULL, 0, 1");
        Assert.Equal(s.B, Assert.Single(next, r => r.Action != "Skipped").View);
        Assert.True(await KnowsVersionAsync(s.B, "2"));
    }

    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task A_table_that_cannot_be_made_is_named_and_the_others_are_new()
    {
        var s = await SheetsAsync();
        await RunAsync($"""
            EXEC sys.sp_executesql N'CREATE TRIGGER StopOneView ON DATABASE FOR ALTER_VIEW AS
            IF CAST(EVENTDATA() AS nvarchar(max)) LIKE N''%<ObjectName>{s.B}</ObjectName>%'' THROW 51000, N''secret of the server'', 1;';
            """);
        var status = new ReportViewStatus();
        await using (var db = _sql.CreateContext())
        {
            var failed = await Assert.ThrowsAsync<SqlException>(
                () => new ReportViewGenerator(db, status).GenerateStableViewsAsync(s.TemplateId, s.V2, CancellationToken.None));
            Assert.Equal(50422, failed.Number);
            Assert.Contains("secret of the server", failed.Message, StringComparison.Ordinal);   // for the log
        }

        var card = Assert.Single(status.Snapshot()).Message;
        Assert.Contains($"rpt.{s.B} were not made (error 51000)", card, StringComparison.Ordinal);
        Assert.Contains("Remove the cause and run it again", card, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", card, StringComparison.Ordinal);
        Assert.Equal((true, false, true), (await KnowsVersionAsync(s.A, "2"), await KnowsVersionAsync(s.B, "2"), await KnowsVersionAsync(s.C, "2")));
        Assert.True(await LockIsFreeAsync(s.TemplateId));

        await RunAsync("DROP TRIGGER StopOneView ON DATABASE");
        var rows = await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1");
        Assert.Equal([(s.A, "Skipped"), (s.B, "Altered"), (s.C, "Skipped")], rows.Select(r => (r.View, r.Action)));
    }

    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task What_is_broken_in_another_template_is_told_while_a_table_still_waits()
    {
        var s = await SheetsAsync();
        var last = await ArrangeAsync();
        await PublishAsync(last.V2);
        await RunAsync($"""
            EXEC sys.sp_executesql N'CREATE TRIGGER StopOneView ON DATABASE FOR ALTER_VIEW AS
            IF CAST(EVENTDATA() AS nvarchar(max)) LIKE N''%<ObjectName>{last.Stable}</ObjectName>%'' THROW 51000, N''secret of the server'', 1;';
            """);
        var status = new ReportViewStatus();
        await using (await LongReader.OnAsync(_sql.ConnectionString, s.B))
        {
            await using var db = _sql.CreateContext();
            await Assert.ThrowsAsync<JobDeferredException>(() => new ReportViewGenerator(db, status).GenerateAllAsync(true, CancellationToken.None));
        }

        await RunAsync("DROP TRIGGER StopOneView ON DATABASE");
        var card = Assert.Single(status.Snapshot()).Message;
        Assert.Contains("rpt." + s.B, card, StringComparison.Ordinal);
        Assert.Contains($"rpt.{last.Stable} were not made (error 51000)", card, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", card, StringComparison.Ordinal);
    }

    /// <summary>A state that went away and came back: the later run finds everything made and has nothing to do, but the earlier one, which read the other state, must stop all the same.</summary>
    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task A_run_with_nothing_to_do_takes_over_too()
    {
        var s = await SheetsAsync();
        await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1");
        await RunAsync($"INSERT INTO rpt.ViewFingerprint (Kind, Id, Fingerprint, ViewsSig) VALUES ('W', {s.TemplateId}, 'the earlier run', '')");
        Assert.All(await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1"), r => Assert.Equal("Skipped", r.Action));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM rpt.ViewFingerprint WHERE Kind = 'W'"));
    }

    /// <summary>The server rolls a call back that was cut off, and the lock goes with its transaction, also when the session stays in a pool.</summary>
    [Theory]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    [InlineData("cancel")]
    [InlineData("time limit")]
    [InlineData("connection lost")]
    public async Task The_lock_of_the_template_is_free_after_a_run_that_was_cut_off(string how)
    {
        var s = await SheetsAsync();
        await using (await LongReader.OnAsync(_sql.ConnectionString, s.B))
        {
            await using var db = _sql.CreateContext();
            using var stop = new CancellationTokenSource();
            var run = Task.Run(() => new ReportViewGenerator(db).GenerateStableViewsAsync(s.TemplateId, s.V2, stop.Token));
            var session = await LongReader.WaitForAnyAsync(_sql.ConnectionString, "LCK_M_SCH_M");
            Assert.False(await LockIsFreeAsync(s.TemplateId, wait: false));
            if (how == "cancel")
            {
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<Exception>(() => run);
            }
            else if (how == "connection lost")
            {
                await RunAsync($"KILL {session}");
                await Assert.ThrowsAnyAsync<Exception>(() => run);
            }
            else
            {
                await Assert.ThrowsAnyAsync<Exception>(() => run);   // refused by the readers: the usual end
                await using var limited = _sql.CreateContext();
                var generator = new ReportViewGenerator(limited, monthRouter: null);
                limited.Database.SetCommandTimeout(3);
                var cut = await Assert.ThrowsAsync<SqlException>(() => generator.GenerateAsync(s.V2, CancellationToken.None));
                Assert.Equal(-2, cut.Number);
            }

            Assert.True(await LockIsFreeAsync(s.TemplateId), $"the lock of the template is still held after: {how}");
            Assert.True(await KnowsVersionAsync(s.A, "2"));   // what was done stays
        }

        await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1");
        Assert.True(await KnowsVersionAsync(s.B, "2"));
    }

    /// <summary>A version published while a run is under way: the run that comes later has read it and goes on; the earlier one stops and writes no old state over it.</summary>
    [Fact]
    [Trait("Requirement", "perf-report-view-own-run-join")]
    public async Task A_later_run_takes_over_and_the_earlier_one_writes_nothing_more()
    {
        var s = await SheetsAsync();
        await using var earlier = await OpenAsync();
        await using var later = await OpenAsync();
        Task<List<(string View, string Action, string? Warning)>> refused;
        Task<List<(string View, string Action, string? Warning)>> goesOn;
        await using (await LongReader.OnAsync(_sql.ConnectionString, s.B))
        {
            refused = DrainAsync(earlier, $"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 0, @DdlLockTimeoutMs = 10000");
            await LongReader.WaitForAsync(_sql.ConnectionString, earlier.ServerProcessId, "LCK_M_SCH_M");
            var v3 = await AddSheetsAsync(s.TemplateId, "3");
            goesOn = DrainAsync(later, $"EXEC rpt.usp_GenerateStableViews {v3}, 0, 0, 60000, @DdlLockTimeoutMs = 60000");
            await LongReader.WaitForAsync(_sql.ConnectionString, later.ServerProcessId, "LCK_M_X");
            var error = await Assert.ThrowsAsync<SqlException>(() => refused);
            Assert.Equal(ReportViewGenerator.BusyError, error.Number);
            Assert.Contains("another run took over", error.Message, StringComparison.Ordinal);
        }

        await goesOn;
        Assert.Equal((true, true, true), (await KnowsVersionAsync(s.A, "3"), await KnowsVersionAsync(s.B, "3"), await KnowsVersionAsync(s.C, "3")));
        Assert.All(await RunAsync($"EXEC rpt.usp_GenerateStableViews {s.V2}, 0, 1"), r => Assert.Equal("Skipped", r.Action));
    }

    /// <summary>A template with a table on each of three sheets; the views know version 1, version 2 is published after.</summary>
    private async Task<Sheets> SheetsAsync()
    {
        var (templateId, code) = await NewTemplateAsync("TBT");
        var versions = new List<int>();
        foreach (var text in new[] { "1", "2" })
        {
            versions.Add(await AddSheetsAsync(templateId, text));
            if (text == "1")
            {
                await RunAsync($"EXEC rpt.usp_GenerateStableViews {versions[0]}, 0, 0");
            }
        }

        return new Sheets(templateId, versions[0], versions[1], Sanitise($"v_{code}_SA_T"), Sanitise($"v_{code}_SB_T"), Sanitise($"v_{code}_SC_T"));
    }

    /// <summary>A published version with the three sheets.</summary>
    private async Task<int> AddSheetsAsync(int templateId, string text)
    {
        var (version, _) = await AddVersionAsync(templateId, text, publish: false, sheetCode: "SA");
        await using var db = _sql.CreateContext();
        foreach (var code in new[] { "SB", "SC" })
        {
            var sheet = new SheetDef(version, EcrCode.Create(code), Name(code), 2);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("A"), Name("A"), 1, CellDataType.String));
            await db.SaveChangesAsync();
        }

        await PublishAsync(version);
        return version;
    }

    private async Task<bool> KnowsVersionAsync(string view, string version)
        => ((string)(await ScalarAsync($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.[{view}]'))"))!).Contains($"THEN N'{version}'", StringComparison.Ordinal);

    /// <summary>Asked by a session of its own outside the pool; the server ends a closed session a moment later, so it may be asked again.</summary>
    private async Task<bool> LockIsFreeAsync(int templateId, bool wait = true)
    {
        await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_sql.ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        var clock = Stopwatch.StartNew();
        while (true)
        {
            await using var command = new SqlCommand($"SELECT APPLOCK_TEST(N'public', N'{LockResource(templateId)}', N'Exclusive', N'Session')", connection);
            if ((int)(await command.ExecuteScalarAsync())! == 1)
            {
                return true;
            }

            if (!wait || clock.Elapsed > TimeSpan.FromSeconds(10))
            {
                return false;
            }

            await Task.Delay(100);
        }
    }
}

/// <summary>A report that reads a view and does not end: it holds the view (Sch-S) until it is let go.</summary>
internal sealed class LongReader : IAsyncDisposable
{
    private readonly SqlConnection writer;
    private readonly SqlTransaction hold;
    private readonly SqlConnection reader;
    private readonly Task<object?> pending;

    private LongReader(SqlConnection writer, SqlTransaction hold, SqlConnection reader, Task<object?> pending)
        => (this.writer, this.hold, this.reader, this.pending) = (writer, hold, reader, pending);

    /// <summary>A writer holds the cells, the reader stands at them with locks of its own (a usual reader of this database would not wait).</summary>
    public static async Task<LongReader> OnAsync(string connectionString, string view)
    {
        var writer = new SqlConnection(connectionString);
        await writer.OpenAsync();
        var hold = (SqlTransaction)await writer.BeginTransactionAsync();
        await using (var cells = new SqlCommand("SELECT COUNT_BIG(*) FROM doc.CellValue WITH (TABLOCKX, HOLDLOCK)", writer, hold))
        {
            await cells.ExecuteScalarAsync();
        }

        var reader = new SqlConnection(connectionString);
        await reader.OpenAsync();
        var select = new SqlCommand(
            $"SET TRANSACTION ISOLATION LEVEL REPEATABLE READ; SELECT COUNT(*) FROM (SELECT COUNT(*) AS n FROM doc.CellValue) AS c CROSS JOIN rpt.[{view}]", reader)
        {
            CommandTimeout = 300,
        };
        var pending = Task.Run(async () =>
        {
            await using (select)
            {
                return await select.ExecuteScalarAsync();
            }
        });
        await WaitForAsync(connectionString, reader.ServerProcessId, "LCK_M_");
        return new LongReader(writer, hold, reader, pending);
    }

    public static Task WaitForAsync(string connectionString, int session, string wait)
        => PollAsync(connectionString, $"session_id = {session} AND wait_type LIKE N'{wait}%'");

    public static Task<int> WaitForAnyAsync(string connectionString, string wait)
        => PollAsync(connectionString, $"database_id = DB_ID() AND wait_type LIKE N'{wait}%'");

    private static async Task<int> PollAsync(string connectionString, string condition)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMinutes(1))
        {
            await using var command = new SqlCommand($"SELECT CAST(MAX(session_id) AS int) FROM sys.dm_exec_requests WHERE {condition}", connection);
            if (await command.ExecuteScalarAsync() is int session)
            {
                return session;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("nobody waits: " + condition);
    }

    public async ValueTask DisposeAsync()
    {
        await hold.RollbackAsync();
        await hold.DisposeAsync();
        await writer.DisposeAsync();
        await pending;
        await reader.DisposeAsync();
    }
}
