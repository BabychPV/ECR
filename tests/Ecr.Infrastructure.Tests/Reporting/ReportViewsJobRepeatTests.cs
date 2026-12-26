// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewsJobRepeatTests.cs
using System.Diagnostics;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// fx-stable-views-job-time-limit: the job of the report views either finishes or changes nothing, does not make again what is current,
/// and does not end well while a template was left out. Its own database: the runs are over all templates.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-stable-views-job-time-limit")]
public sealed class ReportViewsJobRepeatTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_viewsjob");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();

        // Every generation of a version or a template writes its row here; a run that skips it does not.
        await ExecuteAsync("CREATE TABLE dbo.ViewsMade (Kind char(1) NOT NULL, Id int NOT NULL)");
        await ExecuteAsync("CREATE TRIGGER rpt.TR_ViewsMade ON rpt.ViewFingerprint AFTER INSERT, UPDATE AS INSERT INTO dbo.ViewsMade (Kind, Id) SELECT Kind, Id FROM inserted");
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task The_job_of_a_template_makes_nothing_when_the_run_over_all_has_just_made_its_views()
    {
        var first = await TemplateAsync();
        var second = await TemplateAsync();
        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true));
        Assert.Equal(Names(first, second), await MadeAsync());

        await RunJobAsync(new ReportViewsTask(first.TemplateId, first.VersionId));
        Assert.Empty(await MadeAsync());

        // A change of its template is work again, for that template only.
        await ExecuteAsync($"DISABLE TRIGGER cfg.TR_ColumnDef_Immutable ON cfg.ColumnDef; UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE Id = {first.ColumnId}; ENABLE TRIGGER cfg.TR_ColumnDef_Immutable ON cfg.ColumnDef;");
        await RunJobAsync(new ReportViewsTask(first.TemplateId, first.VersionId));
        Assert.Equal(Names(first), await MadeAsync());
        Assert.DoesNotContain(first.Column, await ColumnsAsync(first.View));
        await RunJobAsync(new ReportViewsTask(second.TemplateId, second.VersionId));
        Assert.Empty(await MadeAsync());
    }

    /// <summary>What the texts are made of and a published version can still get: a month name and the month of a row.</summary>
    [Fact]
    public async Task The_job_of_a_template_does_not_wait_for_whoever_changes_the_views_of_another()
    {
        var first = await TemplateAsync();
        var second = await TemplateAsync();
        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true));
        await MadeAsync();

        await using var other = new SqlConnection(_sql.ConnectionString);
        await other.OpenAsync();
        await using var open = (SqlTransaction)await other.BeginTransactionAsync();
        await using (var change = new SqlCommand("EXEC sys.sp_refreshview @v", other, open))
        {
            change.Parameters.AddWithValue("@v", "rpt." + second.View);
            await change.ExecuteNonQueryAsync();
        }

        var job = RunJobAsync(new ReportViewsTask(first.TemplateId, first.VersionId));
        var inTime = await Task.WhenAny(job, Task.Delay(TimeSpan.FromSeconds(30))) == job;
        await open.RollbackAsync();
        await job;
        Assert.True(inTime, "the job waited for the change of another template");
        Assert.Empty(await MadeAsync());
    }

    [Fact]
    public async Task A_new_month_name_or_the_month_of_a_row_is_work_for_the_job()
    {
        var t = await TemplateAsync();
        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true));
        await MadeAsync();

        await using (var db = _sql.CreateContext())
        {
            db.MonthInputAliases.AddRange(t.Months.Select(m => new MonthInputAlias(t.TableId, "Volume", m.Month, m.ColumnId)));
            await db.SaveChangesAsync();
        }

        await RunJobAsync(new ReportViewsTask(t.TemplateId, t.VersionId));
        Assert.Contains("S" + t.TemplateId, await MadeAsync());
        Assert.Contains("Volume", await ColumnsAsync(t.View + "_mm"));

        await ExecuteAsync($"DISABLE TRIGGER cfg.TR_RowDef_Immutable ON cfg.RowDef; UPDATE cfg.RowDef SET MonthNumber = 1 WHERE TableDefId = {t.TableId}; ENABLE TRIGGER cfg.TR_RowDef_Immutable ON cfg.RowDef;");
        await RunJobAsync(new ReportViewsTask(t.TemplateId, t.VersionId));
        Assert.Equal(Names(t), await MadeAsync());
    }

    [Theory]
    [InlineData("_mm")]
    [InlineData("_m")]
    [InlineData("")]
    public async Task A_view_that_is_gone_is_made_again_by_the_run_over_all_and_by_the_job(string suffix)
    {
        var t = await TemplateAsync();
        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true));
        var view = t.View + suffix;
        Assert.NotEmpty(await ColumnsAsync(view));

        await ExecuteAsync($"DROP VIEW rpt.[{view}]");
        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true));
        Assert.NotEmpty(await ColumnsAsync(view));

        await ExecuteAsync($"DROP VIEW rpt.[{view}]");
        await RunJobAsync(new ReportViewsTask(t.TemplateId, t.VersionId));
        Assert.NotEmpty(await ColumnsAsync(view));
    }

    [Fact]
    public async Task The_run_over_all_is_repeated_later_when_another_writer_holds_a_template()
    {
        var t = await TemplateAsync();
        var status = new ReportViewStatus();
        await using (var hold = await OpenAsync())
        {
            await using var tx = (SqlTransaction)await hold.BeginTransactionAsync();
            await using var command = new SqlCommand(
                "DECLARE @rc int; EXEC @rc = sys.sp_getapplock @Resource = @r, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0; IF @rc < 0 THROW 50000, N'no lock', 1;",
                hold, tx);
            command.Parameters.AddWithValue("@r", $"ecr.rpt.stableviews.template.{t.TemplateId}");
            await command.ExecuteNonQueryAsync();

            var later = await Assert.ThrowsAsync<JobDeferredException>(() => RunJobAsync(new ReportViewsTask(0, AllTemplates: true), status));
            Assert.NotNull(Assert.Single(status.Snapshot()).WaitingSince);
            Assert.Contains("being regenerated by another session", later.Message, StringComparison.Ordinal);
            Assert.Empty(await ColumnsAsync(t.View));
        }

        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true), status);
        Assert.NotEmpty(await ColumnsAsync(t.View));
        Assert.Empty(status.Snapshot());
    }

    /// <summary>The time runs out in the middle of the changes of a table: every view of that table is as it was, and the session, back in the pool, holds nobody up.</summary>
    [Fact]
    public async Task A_run_that_is_cut_off_leaves_the_old_views()
    {
        var t = await TemplateAsync();
        await RunJobAsync(new ReportViewsTask(0, AllTemplates: true));
        // The database refuses this change of a published version now; here it only stands for "the views have to change".
        await ExecuteAsync($"DISABLE TRIGGER cfg.TR_ColumnDef_Immutable ON cfg.ColumnDef; UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE Id = {t.ColumnId}; ENABLE TRIGGER cfg.TR_ColumnDef_Immutable ON cfg.ColumnDef;");
        await using (var hold = await OpenAsync())
        {
            // The wide view is changed first; the one made with it is held, so the run stands there until its time is over.
            await using var tx = (SqlTransaction)await hold.BeginTransactionAsync();
            await using var command = new SqlCommand($"EXEC sys.sp_refreshview N'rpt.{t.View}_mm'", hold, tx);
            await command.ExecuteNonQueryAsync();
            await using var run = await OpenAsync();
            await using var generate = new SqlCommand($"EXEC rpt.usp_GenerateStableViews {t.VersionId}, 0, 0, @DdlLockTimeoutMs = 120000", run) { CommandTimeout = 20 };
            var cut = await Assert.ThrowsAsync<SqlException>(() => generate.ExecuteNonQueryAsync());
            Assert.Equal(-2, cut.Number);
        }

        Assert.Contains(t.Column, await ColumnsAsync(t.View));
        Assert.Contains(t.Column, await ColumnsAsync(t.View + "_mm"));
        await RunJobAsync(new ReportViewsTask(t.TemplateId, t.VersionId));
        Assert.DoesNotContain(t.Column, await ColumnsAsync(t.View));
        Assert.DoesNotContain(t.Column, await ColumnsAsync(t.View + "_mm"));
    }

    /// <summary>The largest template takes minutes: a step of the job has the time of the run over all, also with a short limit around it.</summary>
    [Fact]
    public async Task The_job_of_a_template_has_the_time_of_the_run_over_all()
    {
        var t = await TemplateAsync();
        using var limits = new Limits(_sql.ConnectionString);
        await using var db = _sql.CreateContext();
        db.Database.SetCommandTimeout(60);
        await new ReportViewsJob(db, new ReportViewGenerator(db)).ExecuteAsync(
            new ReportViewsTask(t.TemplateId, t.VersionId), Substitute.For<IJobProgress>(), CancellationToken.None);
        Assert.Equal(ReportViewGenerator.AllTemplatesTimeoutSeconds, Assert.Single(limits.Generation));
        Assert.Equal(60, db.Database.GetCommandTimeout());
    }

    /// <summary>
    /// The views of a version fail with an error that the context repeats, and the last attempt fails too: the stable views are made all the same,
    /// and the health card and the log name the error of the server. The number of the error is added to the ones repeated, as 1205 is one.
    /// </summary>
    [Fact]
    public async Task A_lasting_transient_failure_is_on_the_card_and_costs_no_stable_view()
    {
        const int lasting = 50999;
        var t = await TemplateAsync();
        var status = new ReportViewStatus();
        var log = new Lines();
        await ExecuteAsync("EXEC sp_rename N'rpt.usp_GenerateTemplateViews', N'usp_GenerateTemplateViews_Kept'");
        try
        {
            await ExecuteAsync($"""
                CREATE PROCEDURE rpt.usp_GenerateTemplateViews @TemplateVersionId int = NULL, @MonthRouting bit = 0, @OnlyIfChanged bit = 0, @DdlTotalBudgetMs int = NULL
                AS THROW {lasting}, N'an invented failure that lasts', 1;
                """);
            await using var db = Repeating(_sql.ConnectionString, lasting);

            var error = await Assert.ThrowsAsync<SqlException>(() => new ReportViewGenerator(db, status, log).GenerateAsync(t.VersionId, CancellationToken.None));

            Assert.Equal(lasting, error.Number);
        }
        finally
        {
            await ExecuteAsync("DROP PROCEDURE IF EXISTS rpt.usp_GenerateTemplateViews;");
            await ExecuteAsync("EXEC sp_rename N'rpt.usp_GenerateTemplateViews_Kept', N'usp_GenerateTemplateViews'");
        }

        Assert.Contains(t.Column, await ColumnsAsync(t.View));
        Assert.Equal(lasting, Assert.Single(status.Snapshot()).Code);
        Assert.Contains(log.All, line => line.Contains("50999", StringComparison.Ordinal));
    }

    /// <summary>The database can't be opened, however often it is tried: the card names the error of the server, not that the attempts ran out.</summary>
    [Fact]
    public async Task A_database_that_does_not_open_is_on_the_card()
    {
        const int cannotOpen = 4060;
        var nowhere = new SqlConnectionStringBuilder(_sql.ConnectionString) { InitialCatalog = "EcrTest_NoSuchDatabase", ConnectRetryCount = 0, Pooling = false };
        var status = new ReportViewStatus();
        await using var db = Repeating(nowhere.ConnectionString, cannotOpen);

        var error = await Assert.ThrowsAsync<SqlException>(() => new ReportViewGenerator(db, status).GenerateAsync(1, CancellationToken.None));

        Assert.Equal(cannotOpen, error.Number);
        Assert.Equal(cannotOpen, Assert.Single(status.Snapshot()).Code);
    }

    private static EcrDbContext Repeating(string connection, int error)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connection, server => server.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(10), [error]))
            .Options);

    private sealed class Lines : ILogger<ReportViewGenerator>
    {
        public List<string> All { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Add(formatter(state, exception));
    }

    /// <summary>The time limit of each call that makes the views of versions in one database, as it goes to the server.</summary>
    private sealed class Limits : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _database;
        private readonly List<IDisposable> _subscriptions = [];

        public Limits(string connection)
        {
            _database = new SqlConnectionStringBuilder(connection).InitialCatalog;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public List<int> Generation { get; } = [];

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal)
                && value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is SqlCommand { Connection: { } connection } command
                && connection.Database == _database
                && command.CommandText.Contains("usp_GenerateTemplateViews", StringComparison.Ordinal))
            {
                Generation.Add(command.CommandTimeout);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscriptions.ForEach(s => s.Dispose());
    }

    private static List<string> Names(params Made[] templates)
        => [.. templates.SelectMany(t => new[] { "S" + t.TemplateId, "V" + t.VersionId }).Order(StringComparer.Ordinal)];

    private sealed record Made(
        int TemplateId, int VersionId, int TableId, int ColumnId, string Column, string View, List<(byte Month, int ColumnId)> Months);

    /// <summary>A published template with a text column, a number and a number for each month.</summary>
    private async Task<Made> TemplateAsync()
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1, monthColumns: 12);
        await using var db = _sql.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
        version.Publish(publishedByUserId: 1, Now);
        await db.SaveChangesAsync();
        var template = await db.Templates.SingleAsync(x => x.Id == version.TemplateId);
        var table = await db.TableDefs.SingleAsync(x => x.Id == doc.TableDefId);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == table.Id).OrderBy(c => c.Id).ToListAsync();
        return new Made(
            template.Id, version.Id, table.Id, columns[0].Id, columns[0].Code,
            Regex.Replace($"v_{template.Code}_{doc.SheetCode}_{table.Code}", "[^A-Za-z0-9_]", "_"),
            [.. columns.Where(c => c.MonthNumber is not null).Select(c => (c.MonthNumber!.Value, c.Id))]);
    }

    private async Task RunJobAsync(ReportViewsTask task, ReportViewStatus? status = null)
    {
        await using var db = _sql.CreateContext();
        await new ReportViewsJob(db, new ReportViewGenerator(db, status), status).ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>The versions (V) and templates (S) whose views were made since the last question; T and W are marks of a template under way.</summary>
    private async Task<List<string>> MadeAsync()
    {
        var made = await ListAsync("SELECT DISTINCT Kind + CAST(Id AS varchar(12)) FROM dbo.ViewsMade WHERE Kind IN ('S', 'V')");
        await ExecuteAsync("DELETE FROM dbo.ViewsMade");
        made.Sort(StringComparer.Ordinal);
        return made;
    }

    private Task<List<string>> ColumnsAsync(string view)
        => ListAsync($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'rpt.[{view}]')");

    private async Task<List<string>> ListAsync(string text)
    {
        var list = new List<string>();
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
