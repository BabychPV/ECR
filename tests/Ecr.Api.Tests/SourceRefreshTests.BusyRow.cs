using System.Data.Common;
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// "Done" of a refresh means that the values are in the sheet, whichever way they come: a mapped cell, a cell bound to the source, the time window
/// of a row, a row of an event. A row that is being edited holds the refresh, up to its limit.
/// </summary>
public sealed partial class SourceRefreshTests
{
    /// <summary>
    /// The row is being edited at every attempt of the write: the refresh is not over, and the sheet cannot be approved, until the value has come.
    /// Before, the refresh ended well and the value was lost.
    /// </summary>
    [Theory]
    [InlineData("mapped")]
    [InlineData("bound")]
    [InlineData("window")]
    [InlineData("event")]
    [Trait("AC", "AC-2")]
    public async Task Approval_waits_for_a_value_that_met_a_row_being_edited(string way)
    {
        var submitted = way is "mapped" or "bound";
        var w = submitted ? await WorldAsync(monthsInColumns: way == "bound", bound: way == "bound") : await RowsWorldAsync(way == "event");
        var busy = new BusyRow();
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await UntilAsync(() => Task.FromResult(busy.Times > 0));
        Assert.NotNull(await StateAsync(approver, w));
        if (submitted)
        {
            // The other two sheets are not submitted: there the state above is what submitting looks at.
            using var refused = await ApproveAsync(approver, w);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        }

        // The edit is over when the write of the refresh itself has met it (its repeat waits, or an event was tried again), or when the refresh
        // has ended without the value.
        await using var db = Context();
        var again = way == "window"
            ? FormattableString.Invariant($"IRowWindowFetchJob~%{w.Doc.TableInstanceId}%")
            : OwnRepeat(w);
        await UntilAsync(async () => await JobsAsync(db, RefreshOf(w)) == 0
                                     || (way == "event" ? busy.Times > 1 : await JobsAsync(db, again) > 0));
        busy.Release();
        await EndedAsync(db, w);

        var numbers = await NumbersAsync(db, w);
        decimal[] expected = way switch { "window" => [8m], "event" => [3m, 4m], _ => [7m] };
        Assert.True(expected.SequenceEqual(numbers), $"The refresh is over, the numbers are: {string.Join("; ", numbers)}");
        Assert.Null(await StateAsync(approver, w));
    }

    /// <summary>
    /// The shared job of the collection has folded the bound cells for all documents, but the row of this one was being edited and the value is not
    /// in the cell; its repeat has not come. The refresh writes it: a fold alone does not mean that the value is there.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Bound_cell_that_is_folded_but_not_written_is_written_by_the_refresh()
    {
        var w = await WorldAsync(monthsInColumns: true, bound: true);
        using var app = BusyHost(w, new BusyRow(free: true));
        using var approver = await SignInAsync(app, w.Approver);
        await using var db = Context();
        await ReadAlreadyAsync(db, w.SourceId, 7m);
        var binding = await db.CellSourceBindings.Where(b => b.TableDefId == w.Doc.TableDefId).Select(b => b.Id).SingleAsync();
        db.CellSourceValues.Add(new CellSourceValue(
            binding, w.Doc.TableInstanceId, PeriodKeyValue, 7m, 100m, 1, MonthStart, MonthStart.AddDays(31), DateTime.UtcNow.AddMinutes(1)));
        await db.SaveChangesAsync();

        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await EndedAsync(db, w);

        Assert.Equal(7m, await NumberAsync(db, w));
        Assert.Null(await StateAsync(approver, w));
    }

    /// <summary>
    /// The row is still being edited at the limit of the hold: the refresh ends as failed and names the source, not as done, and the sheet can be
    /// approved.
    /// </summary>
    [Theory]
    [InlineData("mapped")]
    [InlineData("window")]
    [Trait("AC", "AC-2")]
    public async Task Row_edited_until_the_limit_ends_the_refresh_as_failed(string way)
    {
        var w = way == "mapped" ? await WorldAsync(monthsInColumns: false) : await RowsWorldAsync(events: false);
        var busy = new BusyRow();
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await using var db = Context();
        var refresh = RefreshOf(w);
        try
        {
            await UntilAsync(() => Task.FromResult(busy.Times > 0));
            await UntilAsync(async () => await db.Database.ExecuteSqlAsync($"""
                UPDATE itg.JobProgress
                SET AvailableAt = SYSUTCDATETIME(),
                    Payload = JSON_MODIFY(Payload, '$.requestedAt', CONVERT(varchar(30), DATEADD(MINUTE, -121, SYSUTCDATETIME()), 126) + 'Z')
                WHERE [State] = 'Queued' AND TargetKey LIKE {refresh}
                """) == 1);
            await UntilAsync(async () => await JobsAsync(db, refresh) == 0);

            var state = await StateAsync(approver, w);
            Assert.Equal(("Failed", w.SourceName), (state?.GetProperty("state").GetString(), state?.GetProperty("sources").GetString()));
            if (way == "mapped")
            {
                Assert.Equal(5m, await NumberAsync(db, w));
                using var approved = await ApproveAsync(approver, w);
                Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            // The repeats end quickly: other tests of this database wait for an empty queue.
            busy.Release();
        }

        await UntilAsync(async () =>
        {
            await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET AvailableAt = SYSUTCDATETIME() WHERE [State] = 'Queued' AND AvailableAt > SYSUTCDATETIME()");
            return !await db.JobProgresses.AsNoTracking().AnyAsync(j => j.State == "Queued" || j.State == "Running");
        });
    }

    /// <summary>The repeat of the write fails or dies with its worker: the refresh does not need it, writes the value itself and ends.</summary>
    [Theory]
    [InlineData("failed")]
    [InlineData("dead")]
    [Trait("AC", "AC-2")]
    public async Task Refresh_ends_when_the_repeat_of_the_write_does_not_come(string repeat)
    {
        var w = await WorldAsync(monthsInColumns: false);
        var busy = new BusyRow();
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await PostAsync(approver, w, HttpStatusCode.Accepted);
        await using var db = Context();
        var again = OwnRepeat(w);
        await UntilAsync(async () => await db.Database.ExecuteSqlAsync(repeat switch
        {
            "failed" => (FormattableString)$"UPDATE itg.JobProgress SET [State] = 'Failed' WHERE [State] = 'Queued' AND TargetKey LIKE {again}",
            _ => $"""
                UPDATE itg.JobProgress
                SET [State] = 'Running', ClaimToken = NEWID(), LeaseUntil = DATEADD(SECOND, -5, SYSUTCDATETIME()), ReclaimCount = {JobQueueLimits.MaxReclaims}
                WHERE [State] = 'Queued' AND TargetKey LIKE {again}
                """,
        }) == 1);
        busy.Release();
        await UntilAsync(async () => await JobsAsync(db, RefreshOf(w)) == 0);
        await EndedAsync(db, w);
        Assert.Equal(7m, await NumberAsync(db, w));
        using var approved = await ApproveAsync(approver, w);
        Assert.True(approved.StatusCode == HttpStatusCode.NoContent, await approved.Content.ReadAsStringAsync());
    }

    /// <summary>When the sources are read, the refresh does not look at the queue for each of its streams.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Writing_does_not_ask_the_queue_for_each_stream()
    {
        var w = await WorldAsync(monthsInColumns: false);
        await using var arrange = Context();
        await ReadAlreadyAsync(arrange, w.SourceId, 7m);
        var one = await LooksAsync();

        var row = await arrange.EntityFieldMaps.Where(m => m.SourceEntityId == w.SourceId).Select(m => m.TargetRowKey!).SingleAsync();
        var data = await arrange.SourceEntities.Where(e => e.Id == w.SourceId).Select(e => e.DataSourceId).SingleAsync();
        for (var i = 0; i < 3; i++)
        {
            var more = new SourceEntity(data, $"More {Guid.NewGuid():N}"[..20], RegistrySourceKind.External);
            arrange.SourceEntities.Add(more);
            await arrange.SaveChangesAsync();
            var map = EntityFieldMap.ToColumn(more.Id, "Value", w.Doc.ColumnDefIds[0]);
            map.SetMaterialization(row, AggregationKind.Sum);
            arrange.EntityFieldMaps.Add(map);
            await arrange.SaveChangesAsync();
            await ReadAlreadyAsync(arrange, more.Id, 7m);
        }

        var four = await LooksAsync();
        output.WriteLine($"looks at the queue while writing: {one.Looks} with {one.Written} stream(s), {four.Looks} with {four.Written}");
        Assert.True(four.Written > one.Written, $"{one.Written} and {four.Written} streams written");
        Assert.Equal(one.Looks, four.Looks);

        async Task<(int Looks, int Written)> LooksAsync()
        {
            var looks = new Looks();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(looks).Options);
            var queue = Substitute.For<IJobQueue>();
            queue.SupportsContinuation.Returns(true);
            var materialize = Substitute.For<IMaterializeCollectedDataJob>();
            var job = new SourceRefreshJob(
                db, Substitute.For<IBackgroundJobScheduler>(), Substitute.For<IRowStore>(), materialize, Substitute.For<IRowWindowFetchJob>(),
                new SystemClock(), SourceRefreshSettings.Default, queue);
            await job.ExecuteAsync(
                new SourceRefreshRequest(w.Doc.DocumentId, PeriodKeyValue, DateTime.UtcNow), Substitute.For<IJobProgress>(), CancellationToken.None);
            return (looks.Count, materialize.ReceivedCalls().Count());
        }
    }

    /// <summary>The month was read a moment ago: a refresh does not ask the source again and goes on to the writing.</summary>
    private static async Task ReadAlreadyAsync(EcrDbContext db, int source, decimal value)
    {
        var store = new CollectionStore(db, new SystemClock());
        var run = await store.StartRunAsync(source, MonthStart.AddDays(-2), MonthStart.AddDays(40), isCatchUp: false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(run, source, [new SourceDataPoint("Value", MonthStart.AddDays(10), value, null, null, "Good")], CancellationToken.None);
        await store.FinishRunAsync(run, "Succeeded", 1, null, CancellationToken.None);
    }

    private static Task<List<decimal>> NumbersAsync(EcrDbContext db, World w) => (
            from r in db.TableRows.AsNoTracking()
            where r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == w.Doc.TableInstanceId && !r.IsDeleted
            join c in db.CellValues.AsNoTracking() on new { r.PeriodKeyValue, r.Id } equals new { c.PeriodKeyValue, Id = c.TableRowId }
            where c.ColumnDefId == w.ColumnId && c.ValueNumeric != null
            orderby c.ValueNumeric
            select c.ValueNumeric!.Value)
        .ToListAsync();

    private static string RefreshOf(World w) => FormattableString.Invariant($"ISourceRefreshJob~doc{w.Doc.DocumentId}-%");

    /// <summary>
    /// The repeat of the write of the refresh itself. The collection it starts queues its own job for the table in all documents, which can meet
    /// the same edit and has a repeat with another target.
    /// </summary>
    private static string OwnRepeat(World w)
        => FormattableString.Invariant($"IMaterializeCollectedDataJob~conflict-e{w.SourceId}-i{w.Doc.TableInstanceId}-%");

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

    /// <summary>Counts the looks at the jobs of a target.</summary>
    private sealed class Looks : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ecr:source-job-lookup", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _count);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>A row that somebody edits until the test ends it.</summary>
    private sealed class BusyRow(bool free = false)
    {
        private volatile bool _free = free;
        private int _times;

        /// <summary>How many writes have met the edit.</summary>
        public int Times => Volatile.Read(ref _times);

        public void Release() => _free = true;

        public bool TryMeet()
        {
            if (_free)
            {
                return false;
            }

            Interlocked.Increment(ref _times);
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
            foreach (var argument in args ?? [])
            {
                switch (argument)
                {
                    case IReadOnlyList<IntegrationCellValue> { Count: > 0 } cells when _row.TryMeet():
                        return Task.FromResult(Conflict(cells.Select(c => c.RowKey)));
                    case IReadOnlyList<IntegrationRowUpsert> { Count: > 0 } rows when _row.TryMeet():
                        return Task.FromResult(Conflict(rows.Select(r => r.RowKey)));
                    case IReadOnlyList<IntegrationInstanceWrite> { Count: > 0 } writes when _row.TryMeet():
                        return Task.FromResult<IReadOnlyList<IntegrationBatchOutcome>>(
                            [.. writes.Select(x => new IntegrationBatchOutcome(Conflict(x.Cells.Select(c => c.RowKey)), null))]);
                }
            }

            return targetMethod!.Invoke(_inner, args);
        }

        private static IntegrationWriteResult Conflict(IEnumerable<string> rows) => new(0, [], WriteConflicts: [.. rows.Select(r => $"{r}:V")]);
    }
}
