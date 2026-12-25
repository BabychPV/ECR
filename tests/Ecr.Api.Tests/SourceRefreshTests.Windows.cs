using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Rows that ask the source for a value of their own time window, step by step: the job of the refresh is run by hand, and nothing else runs in
/// the application.
/// </summary>
public sealed partial class SourceRefreshTests
{
    /// <summary>
    /// A person clears the start and the end of a row whose last reading had failed: there is nothing to read for the row any more. The refresh
    /// ends as done, and the failure is not told about a window that is not there. Before, a number that had met an edit held the refresh, and
    /// with it submitting and approving, up to the limit of two hours, and a source that had refused was named at every press.
    /// </summary>
    [Theory]
    [InlineData(ErrorCodes.CellConflict)]
    [InlineData(ErrorCodes.SourceUnavailable)]
    [Trait("AC", "AC-2")]
    [Trait("Card", "D43")]
    public async Task Row_whose_window_was_cleared_does_not_hold_the_refresh(string code)
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var asked = DateTime.UtcNow.AddMinutes(-1);
        await RecordedAsync(db, w, RowWindowValueStatus.SourceError, code, asked.AddSeconds(30));
        Assert.Equal(2, await ClearWindowsAsync(db, w));
        var source = new RowsSource(w.SourceName, refuses: false);
        using var app = StoppedHost(source);
        try
        {
            var end = await StepAsync(app, w, asked);

            Assert.True(end is null, $"The refresh is not done: {end?.GetType().Name} {end?.Message}");
            Assert.Equal(0, source.Windows);
            Assert.Equal(RowWindowValueStatus.InvalidWindow, await StatusAsync(db, w));
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// The last reading of a row had failed, and then its source was switched off, or its selector was moved to a source that is switched off. Such a
    /// source is not asked, so nothing can end the failure: the refresh ends as done and names nobody. Before, a number that had met an edit held the
    /// refresh up to the limit of two hours, and a source that had refused was named at every press.
    /// </summary>
    /// <remarks>Mutation: leave out the check of the source in <c>WindowErrorsAsync</c> (own source), or the record of a row that has moved (other one).</remarks>
    [Theory]
    [InlineData(false, ErrorCodes.CellConflict)]
    [InlineData(false, ErrorCodes.SourceUnavailable)]
    [InlineData(true, ErrorCodes.CellConflict)]
    [InlineData(true, ErrorCodes.SourceUnavailable)]
    [Trait("AC", "AC-2")]
    [Trait("Card", "D43")]
    public async Task Row_whose_source_is_switched_off_does_not_hold_the_refresh(bool moved, string code)
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var asked = DateTime.UtcNow.AddMinutes(-1);
        await RecordedAsync(db, w, RowWindowValueStatus.SourceError, code, asked.AddSeconds(30));
        var off = moved ? await MoveToAnotherSourceAsync(db, w) : w.SourceId;
        await db.SourceEntities.Where(e => e.Id == off).ExecuteUpdateAsync(e => e.SetProperty(x => x.IsActive, false));
        var source = new RowsSource(w.SourceName, refuses: false);
        using var app = StoppedHost(source);
        try
        {
            var end = await StepAsync(app, w, asked);

            Assert.True(end is null, $"The refresh is not done: {end?.GetType().Name} {end?.Message}");
            Assert.Equal(0, source.Windows);
            Assert.Equal(
                moved || code == ErrorCodes.CellConflict ? RowWindowValueStatus.NotApplicable : RowWindowValueStatus.SourceError,
                await StatusAsync(db, w));

            // The source is switched on: the row is read, whatever the last record says.
            await db.SourceEntities.Where(e => e.Id == off).ExecuteUpdateAsync(e => e.SetProperty(x => x.IsActive, true));
            if (moved || code == ErrorCodes.CellConflict)
            {
                Assert.Null(await StepAsync(app, w, DateTime.UtcNow));
                Assert.Equal(1, source.Windows);
                Assert.Equal([8m], await NumbersAsync(db, w));
            }
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// The job of the table is reading the windows (an edit has queued it), or is to begin, when a person asks for the newest values. The refresh
    /// waits for it as for any other reading, says for what, and does not ask the source for the same rows beside it; then it reads what is left. A
    /// job that takes longer than a reading may take holds nobody, and neither does a repeat that is put off.
    /// </summary>
    [Theory]
    [InlineData("Running", 1, true)]
    [InlineData("Running", 31, false)]
    [InlineData("Queued", 1, true)]
    [InlineData("Queued", 31, false)]
    [InlineData("Queued", -5, false)]
    [Trait("AC", "AC-P")]
    [Trait("Card", "D43")]
    public async Task Windows_that_a_job_is_reading_are_not_read_beside_it(string state, int minutes, bool waits)
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var target = DbBackgroundJobScheduler.TargetKeyOf<IRowWindowFetchJob>(RowWindowFetchTarget.Of(w.Doc.TableInstanceId));
        var began = DateTime.UtcNow.AddMinutes(-minutes);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress
                (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, Lane, AvailableAt, TargetKey)
            VALUES ({$"windows-{Guid.NewGuid():N}"}, N'Ecr.Test.Windows', {state}, 20, {began}, {began}, {began}, {began}, 'default', {began}, {target});
            """);
        var source = new RowsSource(w.SourceName, refuses: false);
        using var app = StoppedHost(source);
        try
        {
            var asked = DateTime.UtcNow;
            if (waits)
            {
                var said = new Said();
                var end = await StepAsync(app, w, asked, said);
                Assert.True(end is JobContinuedException, $"The refresh did not wait: {end?.Message ?? "done"}, windows read: {source.Windows}");
                Assert.Equal(0, source.Windows);
                Assert.True(
                    JobProgressMessageCodec.TryDecode(said.Last, out var why) && why.Key == "jobs.sourceRefreshOtherJobReads"
                    && why.Params?.GetValueOrDefault("sources") == w.SourceName,
                    $"The refresh waits and does not say for what: {said.Last ?? "nothing"}");
                await ShowsReadingAsync(db, w, said.Last!);
                await db.JobProgresses.Where(j => j.TargetKey == target).ExecuteUpdateAsync(j => j.SetProperty(x => x.State, "Succeeded"));
            }

            Assert.Null(await StepAsync(app, w, asked));
            Assert.Equal(1, source.Windows);
            Assert.Equal([8m], await NumbersAsync(db, w));
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// The mapping of a column is switched off after its last reading had failed, while another column of the table still has one: nobody asks for the
    /// first column any more. The refresh ends as done and names nobody. Before, the source was named at every press, for good.
    /// </summary>
    /// <remarks>Mutation: leave out the check of the mapping in <c>WindowErrorsAsync</c>.</remarks>
    [Theory]
    [InlineData(ErrorCodes.CellConflict)]
    [InlineData(ErrorCodes.SourceUnavailable)]
    [Trait("AC", "AC-2")]
    [Trait("Card", "D43")]
    public async Task Failure_of_a_mapping_that_is_switched_off_is_not_told(string code)
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var asked = DateTime.UtcNow.AddMinutes(-1);
        await RecordedAsync(db, w, RowWindowValueStatus.SourceError, code, asked.AddSeconds(30));
        await AnotherColumnAsync(db, w);
        await db.RowWindowMaps.Where(m => m.TargetColumnDefId == w.ColumnId).ExecuteUpdateAsync(m => m.SetProperty(x => x.IsActive, false));
        var source = new RowsSource(w.SourceName, refuses: false);
        using var app = StoppedHost(source);
        try
        {
            var end = await StepAsync(app, w, asked);

            Assert.True(end is null, $"The refresh is not done: {end?.GetType().Name} {end?.Message}");
            Assert.Equal(1, source.Windows);
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>Whether other jobs read the windows of the tables is asked once for all tables of the document, not once for each.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    [Trait("Card", "D43")]
    public async Task Jobs_of_all_tables_with_windows_are_looked_up_in_one_command()
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var one = await LooksAsync();
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        for (var i = 0; i < 2; i++)
        {
            var table = await builder.AddTableAsync(w.Doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, rowCount: 1);
            await AnotherColumnAsync(db, w with { Doc = table });
        }

        var three = await LooksAsync();
        output.WriteLine($"looks at the running jobs: {one.Looks} with {one.Tables} table(s), {three.Looks} with {three.Tables}");
        Assert.Equal((1, 3), (one.Tables, three.Tables));
        Assert.Equal(one.Looks, three.Looks);

        async Task<(int Looks, int Tables)> LooksAsync()
        {
            var looks = new Looks("UX_JobProgress_Target_Running");
            await using var context = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(looks).Options);
            var queue = Substitute.For<IJobQueue>();
            queue.SupportsContinuation.Returns(true);
            var lease = new JobLeaseContext();
            lease.Bind(new JobClaimToken($"refresh-{Guid.NewGuid():N}", Guid.NewGuid()));
            var windows = Substitute.For<IRowWindowFetchJob>();
            var job = new SourceRefreshJob(
                context, Substitute.For<IBackgroundJobScheduler>(), Substitute.For<IRowStore>(), Substitute.For<IMaterializeCollectedDataJob>(), windows,
                new SystemClock(), SourceRefreshSettings.Default, queue, lease);
            async Task RunAsync() => await job.ExecuteAsync(
                new SourceRefreshRequest(w.Doc.DocumentId, PeriodKeyValue, DateTime.UtcNow), Substitute.For<IJobProgress>(), CancellationToken.None);
            await RunAsync();
            var (counted, tables) = (looks.Count, windows.ReceivedCalls().Count());

            // The first run pays for the plans, the second one shows the price.
            var cost = await ConnectionCost.OfAsync(context, RunAsync);
            output.WriteLine($"{tables} table(s): {cost.Commands} commands, {cost.Pages} pages");
            return (counted, tables);
        }
    }

    // -- the refresh by hand ----------------------------------------------

    /// <summary>An application with the queue in the database that nobody works on.</summary>
    private EcrApiFactory StoppedHost(RowsSource source) => new(sql)
    {
        Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
        ExtraServices = services =>
        {
            foreach (var loop in services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                         && (d.ImplementationType == typeof(JobWorker) || d.ImplementationType == typeof(RecalcOutboxService))).ToList())
            {
                services.Remove(loop);
            }

            services.RemoveAll<IExternalDataSource>();
            services.AddSingleton<IExternalDataSource>(source);
        },
    };

    /// <summary>One step of a refresh; returns how it ended: <c>null</c> - done.</summary>
    private static async Task<Exception?> StepAsync(EcrApiFactory app, World w, DateTime asked, IJobProgress? progress = null)
    {
        using var scope = app.Services.CreateScope();

        // As the worker does it: a job without a claim is one of the queue in memory.
        scope.ServiceProvider.GetRequiredService<JobLeaseContext>().Bind(new JobClaimToken($"refresh-{Guid.NewGuid():N}", Guid.NewGuid()));
        var job = ActivatorUtilities.CreateInstance<SourceRefreshJob>(scope.ServiceProvider);
        return await Record.ExceptionAsync(() => job.ExecuteAsync(
            new SourceRefreshRequest(w.Doc.DocumentId, PeriodKeyValue, asked), progress ?? Substitute.For<IJobProgress>(), CancellationToken.None));
    }

    /// <summary>What a job has said about itself.</summary>
    private sealed class Said : IJobProgress
    {
        public string? Last { get; private set; }

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            Last = message;
            return Task.CompletedTask;
        }
    }

    /// <summary>The people who have the sheet open see "reading" and not "waiting for its turn" while the refresh says this.</summary>
    private static async Task ShowsReadingAsync(EcrDbContext db, World w, string message)
    {
        var key = DbBackgroundJobScheduler.TargetKeyOf<ISourceRefreshJob>(SourceRefreshTarget.Of(w.Doc.DocumentId, PeriodKeyValue));
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress
                (JobId, JobCode, [State], [Percent], [Message], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, Lane, AvailableAt, TargetKey, DocumentId)
            VALUES ({$"said-{Guid.NewGuid():N}"}, N'Ecr.Test.Refresh', 'Queued', 60, {message}, {now}, {now}, {now}, {now}, 'default', {now}, {key}, {w.Doc.DocumentId});
            """);
        var live = await new SourceRefreshStore(db, SourceRefreshSettings.Default, new SystemClock())
            .FindLiveAsync(w.Doc.DocumentId, PeriodKeyValue, wholeYear: false, CancellationToken.None);
        Assert.Equal((SourceRefreshStep.Reading, w.SourceName), (live!.Step, live.Sources));
        await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
    }

    /// <summary>A column of the table that asks the same source for the time windows of the rows; its start and end are made if there are none.</summary>
    private static async Task AnotherColumnAsync(EcrDbContext db, World w)
    {
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == w.Doc.TableDefId).ToListAsync();
        var start = columns.Find(c => c.Code == "D_START") ?? new ColumnDef(w.Doc.TableDefId, EcrCode.Create("D_START"), Name("Start"), 20, CellDataType.Date);
        var end = columns.Find(c => c.Code == "D_END") ?? new ColumnDef(w.Doc.TableDefId, EcrCode.Create("D_END"), Name("End"), 21, CellDataType.Date);
        var target = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("D_MORE"), Name("More"), 22, CellDataType.Decimal);
        db.ColumnDefs.AddRange(new[] { start, end, target }.Where(c => c.Id == 0));
        await db.SaveChangesAsync();
        var units = await db.Units.AsNoTracking().Where(u => u.Code == "Sm3" || u.Code == "Sm3_per_h").ToDictionaryAsync(u => u.Code, u => u.Id);
        var map = RowWindowMap.Create(target, start, end, null, RowWindowSummaryKind.Total, isStep: false, units["Sm3"]);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();
        map.AddSource(null, w.SourceId, "tag.more", units["Sm3_per_h"]);
        await db.SaveChangesAsync();
    }

    /// <summary>The window of the row, 14:00 to 14:30 in the time zone of the project (+05:00), was read before with this result.</summary>
    private static async Task RecordedAsync(EcrDbContext db, World w, RowWindowValueStatus status, string? code, DateTime at)
    {
        var map = await db.RowWindowMaps.AsNoTracking().Include(m => m.Sources).SingleAsync(m => m.TargetColumnDefId == w.ColumnId);
        var from = new DateTime(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);
        var value = new RowWindowValue(
            PeriodKeyValue, w.Doc.TableInstanceId, "W1", w.ColumnId, map.Id, w.SourceId, map.Sources.Single().SourceField, from, from.AddMinutes(30),
            map.Summary, map.TargetUnitId, at);
        value.Record(status, RowWindowComputedBy.Local, 18_000m, "Sm3/h", 5m, null, 4, 100m, code);
        db.RowWindowValues.Add(value);
        await db.SaveChangesAsync();
    }

    /// <summary>What clearing the two cells leaves: a cleared cell is not stored.</summary>
    private static async Task<int> ClearWindowsAsync(EcrDbContext db, World w)
    {
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == w.Doc.TableDefId).ToListAsync();
        var window = columns.Where(c => c.Code == "D_START" || c.Code == "D_END").Select(c => c.Id).ToList();
        return await db.CellValues.Where(c => c.PeriodKeyValue == PeriodKeyValue && window.Contains(c.ColumnDefId)).ExecuteDeleteAsync();
    }

    /// <summary>The row gets a selector, and that one names a second source; returns it.</summary>
    private static async Task<int> MoveToAnotherSourceAsync(EcrDbContext db, World w)
    {
        var first = await db.SourceEntities.AsNoTracking().SingleAsync(e => e.Id == w.SourceId);
        var other = new SourceEntity(first.DataSourceId, $"Other {Guid.NewGuid():N}"[..14], RegistrySourceKind.External);
        db.SourceEntities.Add(other);
        await db.SaveChangesAsync();
        var selector = w.Doc.ColumnDefIds[0];
        await db.RowWindowMaps.Where(m => m.TargetColumnDefId == w.ColumnId)
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.SelectorColumnDefId, (int?)selector));
        var map = await db.RowWindowMaps.Include(m => m.Sources).SingleAsync(m => m.TargetColumnDefId == w.ColumnId);
        map.AddSource("FL-2", other.Id, "tag.total", map.Sources.Single().SourceUnitId);
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == w.Doc.TableInstanceId).Select(r => r.Id).SingleAsync();
        db.CellValues.Add(new CellValue(
            new CellAddress(w.Doc.PeriodKey, row, selector), w.Doc.TableDefId, new CellValueData { ValueString = "FL-2" }));
        await db.SaveChangesAsync();
        return other.Id;
    }

    private static Task<RowWindowValueStatus> StatusAsync(EcrDbContext db, World w) => db.RowWindowValues.AsNoTracking()
        .Where(v => v.PeriodKey == PeriodKeyValue && v.TableInstanceId == w.Doc.TableInstanceId && v.IsCurrent)
        .Select(v => v.Status).SingleAsync();

    /// <summary>Other tests of this database wait for an empty queue.</summary>
    private static async Task ForgetJobsAsync(EcrDbContext db, World w)
    {
        var windows = DbBackgroundJobScheduler.TargetKeyOf<IRowWindowFetchJob>(RowWindowFetchTarget.Of(w.Doc.TableInstanceId));
        await db.JobProgresses.Where(j => j.DocumentId == w.Doc.DocumentId || j.TargetKey == windows).ExecuteDeleteAsync();
    }
}
