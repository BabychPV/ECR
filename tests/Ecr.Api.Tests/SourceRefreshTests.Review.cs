using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Row windows in portions, a source that answered somebody else, and the price of a look at the jobs.</summary>
public sealed partial class SourceRefreshTests
{
    /// <summary>
    /// The row is being edited at every attempt of the write: the refresh is not over, and the sheet cannot be approved, until the value has come
    /// with the repeat. Before, the refresh ended well and the value was lost.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-2")]
    public async Task Approval_waits_for_a_value_that_met_a_row_being_edited(bool window)
    {
        var w = window ? await RowsWorldAsync(events: false) : await WorldAsync(monthsInColumns: false);
        var busy = new BusyRow();
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await UntilAsync(() => Task.FromResult(busy.Met));
        Assert.NotNull(await StateAsync(approver, w));
        if (!window)
        {
            // The sheet of the row windows is not submitted: there the state above is what submitting looks at.
            using var refused = await ApproveAsync(approver, w);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        }

        // The edit is over when the write of the refresh itself has met it (its repeat waits), or when the refresh has ended without the value.
        await using var db = Context();
        var again = OwnRepeat(w, window);
        await UntilAsync(async () => await JobsAsync(db, again) > 0 || await JobsAsync(db, RefreshOf(w)) == 0);
        busy.Release();
        await EndedAsync(db, w);

        var numbers = await (
                from r in db.TableRows.AsNoTracking()
                where r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == w.Doc.TableInstanceId && !r.IsDeleted
                join c in db.CellValues.AsNoTracking() on new { r.PeriodKeyValue, r.Id } equals new { c.PeriodKeyValue, Id = c.TableRowId }
                where c.ColumnDefId == w.ColumnId && c.ValueNumeric != null
                select c.ValueNumeric!.Value)
            .ToListAsync();
        Assert.True(numbers.Contains(window ? 8m : 7m), $"The refresh is over, the numbers are: {string.Join("; ", numbers)}");
        Assert.Null(await StateAsync(approver, w));
    }

    /// <summary>
    /// The repeat of the write fails, dies with its worker, or never gets a turn: the refresh ends by itself, in the last case at the limit of the
    /// hold, writes the value it has read and lets the sheet be approved.
    /// </summary>
    [Theory]
    [InlineData("failed")]
    [InlineData("dead")]
    [InlineData("never")]
    [Trait("AC", "AC-2")]
    public async Task Refresh_ends_when_the_repeat_of_the_write_does_not_come(string repeat)
    {
        var w = await WorldAsync(monthsInColumns: false);
        var busy = new BusyRow();
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await using var db = Context();
        var again = OwnRepeat(w, window: false);
        var refresh = RefreshOf(w);
        await UntilAsync(async () => await db.Database.ExecuteSqlAsync(repeat switch
        {
            "failed" => (FormattableString)$"UPDATE itg.JobProgress SET [State] = 'Failed' WHERE [State] = 'Queued' AND TargetKey LIKE {again}",
            "dead" => $"""
                UPDATE itg.JobProgress
                SET [State] = 'Running', ClaimToken = NEWID(), LeaseUntil = DATEADD(SECOND, -5, SYSUTCDATETIME()), ReclaimCount = {JobQueueLimits.MaxReclaims}
                WHERE [State] = 'Queued' AND TargetKey LIKE {again}
                """,
            _ => $"""
                UPDATE itg.JobProgress SET AvailableAt = DATEADD(DAY, 1, SYSUTCDATETIME()) WHERE [State] = 'Queued' AND TargetKey LIKE {again}
                """,
        }) == 1);
        busy.Release();
        try
        {
            if (repeat == "never")
            {
                // Two more steps of the refresh.
                await Task.Delay(TimeSpan.FromSeconds(8));
                using (var early = await ApproveAsync(approver, w))
                {
                    Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
                }

                await UntilAsync(async () => await db.Database.ExecuteSqlAsync($"""
                    UPDATE itg.JobProgress
                    SET CreatedAt = DATEADD(MINUTE, -121, SYSUTCDATETIME()),
                        Payload = JSON_MODIFY(Payload, '$.requestedAt', CONVERT(varchar(30), DATEADD(MINUTE, -121, SYSUTCDATETIME()), 126) + 'Z')
                    WHERE [State] = 'Queued' AND TargetKey LIKE {refresh}
                    """) == 1);
            }

            await UntilAsync(async () => await JobsAsync(db, refresh) == 0);
        }
        finally
        {
            // It would wait until tomorrow: other tests of this database wait for an empty queue.
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE [State] = 'Queued' AND TargetKey LIKE {again}");
        }

        await EndedAsync(db, w);
        Assert.Equal(7m, await NumberAsync(db, w));
        using var approved = await ApproveAsync(approver, w);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
    }

    private static string RefreshOf(World w) => FormattableString.Invariant($"ISourceRefreshJob~doc{w.Doc.DocumentId}-%");

    /// <summary>
    /// The repeat of the write of the refresh itself. The collection it starts queues its own job for the table in all documents, which can meet
    /// the same edit and has a repeat with another target; the refresh does not need that one, it writes the value itself.
    /// </summary>
    private static string OwnRepeat(World w, bool window) => window
        ? FormattableString.Invariant($"IRowWindowFetchJob~%{w.Doc.TableInstanceId}%")
        : FormattableString.Invariant($"IMaterializeCollectedDataJob~conflict-e{w.SourceId}-i{w.Doc.TableInstanceId}-%");

    private static Task<int> JobsAsync(EcrDbContext db, string target) => db.Database
        .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM itg.JobProgress WHERE TargetKey LIKE {target} AND [State] IN ('Queued', 'Running')")
        .SingleAsync();

    private EcrApiFactory BusyHost(World w, BusyRow busy) => new(sql)
    {
        Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
        ExtraServices = services =>
        {
            services.RemoveAll<IExternalDataSource>();
            services.AddSingleton<IExternalDataSource>(new RowsSource(w.SourceName, refuses: false));
            services.RemoveAll<ICollectionRunner>();
            services.AddScoped<ICollectionRunner>(sp => new Runner(new Source { Value = 7m }, sp.GetRequiredService<EcrDbContext>()));
            var real = services.Last(s => s.ServiceType == typeof(ICellPatcher));
            services.AddScoped(sp => BusyPatcher.Over(
                (ICellPatcher)(real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)), busy));
        },
    };

    /// <summary>A row that somebody edits until the test ends it.</summary>
    private sealed class BusyRow
    {
        private volatile bool _met;
        private volatile bool _free;

        /// <summary>Whether a write has met the edit.</summary>
        public bool Met => _met;

        public void Release() => _free = true;

        public bool TryMeet()
        {
            if (_free)
            {
                return false;
            }

            _met = true;
            return true;
        }
    }

    /// <summary>While the row is being edited, a write of the integration is answered as after three attempts on a row changed each time.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1852", Justification = "DispatchProxy derives from this type at run time.")]
    private class BusyPatcher : System.Reflection.DispatchProxy
    {
        private ICellPatcher _inner = null!;
        private BusyRow _row = null!;

        public static ICellPatcher Over(ICellPatcher inner, BusyRow row)
        {
            var proxy = Create<ICellPatcher, BusyPatcher>();
            var busy = (BusyPatcher)(object)proxy;
            busy._inner = inner;
            busy._row = row;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ICellPatcher.ApplyIntegrationAsync)
                && args!.OfType<IReadOnlyList<IntegrationCellValue>>().FirstOrDefault() is { Count: > 0 } cells && _row.TryMeet())
            {
                return Task.FromResult(new IntegrationWriteResult(0, [], WriteConflicts: [.. cells.Select(c => $"{c.RowKey}:V")]));
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    /// <summary>
    /// More rows than one portion: approval waits until the last row is read, and a source that refuses them is asked once for each row.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-2")]
    public async Task Approval_waits_for_the_rows_that_did_not_fit_into_the_first_portion(bool refuses)
    {
        const int rows = 3;
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        for (var n = 2; n <= rows; n++)
        {
            await AnotherWindowRowAsync(db, w, n);
        }

        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, PeriodKeyValue);
        state.Submit(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new RowsSource(w.SourceName, refuses) { BeforeWindow = number => number < rows ? Task.CompletedTask : last.Task };
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalDataSource>();
                services.AddSingleton<IExternalDataSource>(source);
                services.RemoveAll<IRowWindowFetchJob>();
                services.AddScoped<IRowWindowFetchJob>(sp =>
                {
                    var job = ActivatorUtilities.CreateInstance<RowWindowFetchJob>(sp);
                    job.RowsPerRun = 1;
                    return job;
                });
            },
        };
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await UntilAsync(() => Task.FromResult(source.Windows == rows));
        await UntilAsync(async () => !await db.JobProgresses.AsNoTracking().AnyAsync(j =>
            j.DocumentId == w.Doc.DocumentId && (j.State == "Queued" || j.State == "Running") && !j.JobId.StartsWith("ISourceRefreshJob")));

        using (var early = await ApproveAsync(approver, w))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
            Assert.Contains("err.ECR-SUB-4221.sourceRefreshPending", await early.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        last.SetResult();
        await EndedAsync(db, w);
        var numbers = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.ColumnDefId == w.ColumnId && c.ValueNumeric != null)
            .Select(c => c.ValueNumeric!.Value).ToListAsync();
        decimal[] expected = refuses ? [] : [8m, 8m, 8m];
        Assert.Equal(expected, numbers);
        Assert.Equal(rows, source.Windows);
        Assert.Equal(refuses ? "Failed" : null, (await StateAsync(approver, w))?.GetProperty("state").GetString());
        using var approved = await ApproveAsync(approver, w);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The month is still going on. The collection this refresh had joined answered well, but only up to the time of an earlier press: the
    /// source is asked again and is not named as one that did not answer. One that did not answer at all is.
    /// </summary>
    [Theory]
    [InlineData("Succeeded", true)]
    [InlineData("Degraded", false)]
    [Trait("AC", "AC-2")]
    public async Task Source_that_answered_an_earlier_press_is_asked_again(string answer, bool again)
    {
        var w = await WorldAsync(monthsInColumns: false);
        var asked = new DateTime(2026, 1, 20, 10, 5, 0, DateTimeKind.Utc);
        var key = $"ICollectionJob~{SourceRefreshTarget.OfCollection(w.SourceId, MonthStart)}";
        var ended = $"ICollectionJob-{Guid.NewGuid():N}";
        await using var db = Context();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress
                (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, Lane, AvailableAt, TargetKey)
            VALUES ({ended}, N'Ecr.Test.Collection', 'Succeeded', 100, {asked.AddMinutes(-1)}, {asked.AddSeconds(30)}, {asked}, {asked.AddMinutes(-5)},
                    'default', {asked.AddMinutes(-5)}, {key});
            INSERT INTO itg.CollectionRun (SourceEntityId, RangeFrom, RangeTo, StartedAt, FinishedAt, PointsRetrieved, Status, IsCatchUp)
            VALUES ({w.SourceId}, {MonthStart}, {asked.AddMinutes(-5)}, {asked.AddSeconds(-59)}, {asked.AddSeconds(30)}, 1, {answer}, 0);
            """);

        using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
        using var scope = app.Services.CreateScope();

        // As the worker does it: a job without a claim is one of the queue in memory.
        scope.ServiceProvider.GetRequiredService<JobLeaseContext>().Bind(new JobClaimToken($"refresh-{Guid.NewGuid():N}", Guid.NewGuid()));
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(asked.AddMinutes(1));
        var job = ActivatorUtilities.CreateInstance<SourceRefreshJob>(scope.ServiceProvider, clock);
        var end = await Record.ExceptionAsync(() => job.ExecuteAsync(
            new SourceRefreshRequest(w.Doc.DocumentId, PeriodKeyValue, asked, new Dictionary<string, string> { [key] = ended }),
            Substitute.For<IJobProgress>(), CancellationToken.None));

        output.WriteLine($"{end}");
        Assert.Equal(!again, end is Ecr.Application.Errors.SourceRefreshFailedException);
        Assert.Equal(again ? 1 : 0, await db.JobProgresses.CountAsync(j => j.TargetKey == key && j.State == "Queued"));
        await db.JobProgresses.Where(j => j.TargetKey == key).ExecuteDeleteAsync();
    }

    /// <summary>
    /// Another refresh holds the lock of the source longer than this one waits for it. The source is not asked without the lock; when the
    /// lock is free, it is asked once and the value comes.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Source_is_not_asked_without_its_lock()
    {
        var w = await WorldAsync(monthsInColumns: false);
        var source = new Source { Value = 7m };
        using var app = Host(source);
        using var approver = await SignInAsync(app, w.Approver);
        await using var db = Context();
        await using (var other = Context())
        {
            await using var holder = await other.Database.BeginTransactionAsync();
            var name = $"ecr.source-refresh.ICollectionJob~{SourceRefreshTarget.OfCollection(w.SourceId, MonthStart)}";
            await other.Database.ExecuteSqlAsync($"EXEC sp_getapplock @Resource = {name}, @LockMode = 'Exclusive', @LockOwner = 'Transaction';");
            var session = await other.Database.SqlQueryRaw<int>("SELECT CONVERT(int, @@SPID) AS [Value]").SingleAsync();

            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(async () => await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE blocking_session_id = {session}").SingleAsync() > 0);

            // The refresh waits ten seconds for the lock.
            await Task.Delay(TimeSpan.FromSeconds(12));
            Assert.Empty(source.Reads);
            await holder.RollbackAsync();
        }

        await EndedAsync(db, w);

        Assert.Single(source.Reads);
        Assert.Equal(7m, await NumberAsync(db, w));
    }

    /// <summary>A look at the jobs of a source costs the same with one and with a thousand jobs of others, waiting and ended.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Look_at_the_job_of_a_source_does_not_read_the_jobs_of_others()
    {
        const long most = 60;
        var mark = $"look{Guid.NewGuid():N}"[..12];
        var key = $"ICollectionJob~{mark}-own";
        await using var db = Context();
        await db.Database.OpenConnectionAsync();
        try
        {
            await JobsAsync(0, 1);
            await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET TargetKey = {key} WHERE JobId = {mark + "-q-0"}");
            var one = await PagesAsync();
            await JobsAsync(1, 1_000);
            var thousand = await PagesAsync();
            output.WriteLine($"pages of a look: {one} with 1 job, {thousand} with 1000");
            Assert.InRange(one, 1, most);
            Assert.InRange(thousand, 1, most);

            // A waiting refresh is counted; the queue in memory has the target at the start of the job id.
            var inMemory = $"{mark}-memory";
            await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET TargetKey = {$"ISourceRefreshJob~{SourceRefreshTarget.Of(96, PeriodKeyValue)}"} WHERE JobId = {mark + "-q-1"}");
            await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET JobId = {$"{inMemory}~{Guid.NewGuid():N}"}, TargetKey = NULL WHERE JobId = {mark + "-q-2"}");
            Assert.Equal(1, await new SourceJobLookup(db, inDatabase: true).WaitingRefreshesAsync(CancellationToken.None));
            var found = await new SourceJobLookup(db, inDatabase: false).FindAsync(inMemory, knownJobId: null, CancellationToken.None);
            Assert.StartsWith(inMemory + "~", found?.JobId, StringComparison.Ordinal);
        }
        finally
        {
            await db.JobProgresses.Where(j => j.JobId.StartsWith(mark)).ExecuteDeleteAsync();
        }

        Task JobsAsync(int from, int count) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress
                (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, Lane, AvailableAt, TargetKey, Payload)
            SELECT CONCAT({mark}, s.Mark, n.N), N'Ecr.Test.Look', s.[State], 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                   'default', '2099-01-01', CONCAT(s.Kind, {mark}, N'-', n.N), REPLICATE(N'x', 3000)
              FROM (SELECT TOP ({count}) CAST(ROW_NUMBER() OVER (ORDER BY o.object_id) AS int) - 1 + {from} AS N FROM sys.all_objects AS o) AS n
             CROSS JOIN (VALUES (N'-q-', 'Queued', N'ICollectionJob~'), (N'-e-', 'Succeeded', N'ICollectionJob~')) AS s(Mark, [State], Kind);
            """);

        // The least of three after the first: the session counts the pages of a compilation too.
        async Task<long> PagesAsync()
        {
            var lookup = new SourceJobLookup(db, inDatabase: true);
            var pages = long.MaxValue;
            for (var i = 0; i < 4; i++)
            {
                var before = await SessionAsync();
                Assert.Equal(mark + "-q-0", (await lookup.FindAsync(key, knownJobId: null, CancellationToken.None))?.JobId);
                Assert.Equal(mark + "-e-0", (await lookup.FindAsync(key + "-none", mark + "-e-0", CancellationToken.None))?.JobId);
                Assert.Equal(0, await lookup.WaitingRefreshesAsync(CancellationToken.None));
                pages = i == 0 ? pages : Math.Min(pages, await SessionAsync() - before);
            }

            return pages;
        }

        Task<long> SessionAsync()
            => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    private async Task AnotherWindowRowAsync(EcrDbContext db, World w, int number)
    {
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == w.Doc.TableDefId).ToListAsync();
        var (start, end) = (columns.Single(c => c.Code == "D_START").Id, columns.Single(c => c.Code == "D_END").Id);
        var row = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableRows.Add(new TableRow(
            w.Doc.PeriodKey, row, w.Doc.TableInstanceId, RowKey.Create(FormattableString.Invariant($"W{number}")), number, DateTime.UtcNow));
        db.CellValues.Add(new CellValue(
            new CellAddress(w.Doc.PeriodKey, row, start), w.Doc.TableDefId, new CellValueData { ValueDate = new DateTime(2026, 1, 20, 14, 0, 0) }));
        db.CellValues.Add(new CellValue(
            new CellAddress(w.Doc.PeriodKey, row, end), w.Doc.TableDefId, new CellValueData { ValueDate = new DateTime(2026, 1, 20, 14, 30, 0) }));
    }
}
