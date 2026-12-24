using System.Data.Common;
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure;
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
    /// One source gives events to two documents, and a row of the other one is being edited: this document does not wait for it, and the value of
    /// the other one comes by itself when the edit is over.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Row_edited_in_another_document_does_not_hold_the_refresh_of_this_one()
    {
        var w = await RowsWorldAsync(events: true);
        var other = await AnotherEventsDocumentAsync(w);
        var busy = new BusyRow { Only = other.Doc.TableInstanceId };
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await using var db = Context();
        try
        {
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(async () => await JobsAsync(db, RefreshOf(w)) == 0);
            Assert.True(busy.Times > 0, "The row of the other document was not met.");
            Assert.Equal([3m, 4m], await NumbersAsync(db, w));
            Assert.Null(await StateAsync(approver, w));
            Assert.Empty(await NumbersAsync(db, other));

            // The other document does wait for its row.
            var met = busy.Times;
            await PostAsync(approver, other, HttpStatusCode.Accepted);
            await UntilAsync(() => Task.FromResult(busy.Times > met));
            Assert.NotNull(await StateAsync(approver, other));
        }
        finally
        {
            busy.Release();
        }

        // The pause before a later repeat is minutes.
        var events = DbBackgroundJobScheduler.TargetKeyOf<ISourceEventSyncJob>(SourceEventSyncTarget.Of(w.SourceId));
        await UntilAsync(async () =>
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.JobProgress SET AvailableAt = SYSUTCDATETIME() WHERE [State] = 'Queued' AND TargetKey = {events} AND AvailableAt > SYSUTCDATETIME()");
            return await JobsAsync(db, events) == 0;
        });
        await EndedAsync(db, other);
        Assert.Equal([3m, 4m], await NumbersAsync(db, other));
        Assert.Null(await StateAsync(approver, other));
    }

    /// <summary>
    /// The source has nothing for a bound cell, or the sheet does not take the value: that is an answer. Each refresh ends at once as done, nothing
    /// is tried again, and many presses for many documents with one reading fold the window once.
    /// </summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("refused")]
    [Trait("AC", "AC-P")]
    public async Task Cell_that_the_source_cannot_fill_is_folded_once_for_a_reading(string answer)
    {
        var w = await WorldAsync(monthsInColumns: true, bound: true);
        World[] documents = [w, await AnotherDocumentAsync(w), await AnotherDocumentAsync(w)];
        await using var db = Context();
        await ReadAlreadyAsync(db, w.SourceId, answer == "nothing" ? null : 7m);
        var folds = new Looks("MERGE ext.CellSourceValue");
        using var app = BusyHost(w, new BusyRow(free: answer == "nothing") { Refuses = true }, folds);
        using var approver = await SignInAsync(app, w.Approver);
        const int Rounds = 4;
        for (var round = 0; round < Rounds; round++)
        {
            await Task.WhenAll(documents.Select(d => PostAsync(approver, d, HttpStatusCode.Accepted)));
            foreach (var document in documents)
            {
                await UntilAsync(async () => await JobsAsync(db, RefreshOf(document)) == 0);
                Assert.Null(await StateAsync(approver, document));
                Assert.Equal(5m, await NumberAsync(db, document));
            }
        }

        var target = FormattableString.Invariant($"IMaterializeCollectedDataJob~conflict-e{w.SourceId}-%");
        Assert.Equal(0, await JobsAsync(db, target));
        output.WriteLine($"{answer}: {Rounds * documents.Length} presses, {folds.Count} fold(s)");
        Assert.Equal(1, folds.Count);

        // A sheet is returned to work: now the value may be taken, so what was refused is tried again, once.
        var returned = documents[1].Doc.DocumentId;
        await db.ApprovalStates.Where(a => a.DocumentId == returned)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, DocumentStatus.Draft).SetProperty(a => a.ReopenedAt, DateTime.UtcNow)
                .SetProperty(a => a.ReopenedByUserId, 1).SetProperty(a => a.ReopenReason, "test"));
        for (var again = 0; again < 2; again++)
        {
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(async () => await JobsAsync(db, RefreshOf(w)) == 0);
        }

        Assert.Equal(answer == "nothing" ? 1 : 2, folds.Count);

        // The same when a period is opened.
        await db.Periods.Where(p => p.ProjectId == w.Doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.StateChangedAt, DateTime.UtcNow));
        for (var again = 0; again < 2; again++)
        {
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(async () => await JobsAsync(db, RefreshOf(w)) == 0);
        }

        Assert.Equal(answer == "nothing" ? 1 : 3, folds.Count);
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
            var lease = new JobLeaseContext();
            lease.Bind(new JobClaimToken($"refresh-{Guid.NewGuid():N}", Guid.NewGuid()));
            var materialize = Substitute.For<IMaterializeCollectedDataJob>();
            var job = new SourceRefreshJob(
                db, Substitute.For<IBackgroundJobScheduler>(), Substitute.For<IRowStore>(), materialize, Substitute.For<IRowWindowFetchJob>(),
                new SystemClock(), SourceRefreshSettings.Default, queue, lease);
            await job.ExecuteAsync(
                new SourceRefreshRequest(w.Doc.DocumentId, PeriodKeyValue, DateTime.UtcNow), Substitute.For<IJobProgress>(), CancellationToken.None);
            return (looks.Count, materialize.ReceivedCalls().Count());
        }
    }

    /// <summary>The month was read a moment ago: a refresh does not ask the source again and goes on to the writing.</summary>
    private static async Task ReadAlreadyAsync(EcrDbContext db, int source, decimal? value)
    {
        var store = new CollectionStore(db, new SystemClock());
        var run = await store.StartRunAsync(source, MonthStart.AddDays(-2), MonthStart.AddDays(40), isCatchUp: false, null, CancellationToken.None);
        if (value is { } number)
        {
            await store.UpsertRawPointsAsync(run, source, [new SourceDataPoint("Value", MonthStart.AddDays(10), number, null, null, "Good")], CancellationToken.None);
        }

        await store.FinishRunAsync(run, "Succeeded", value is null ? 0 : 1, null, CancellationToken.None);
    }

    /// <summary>Another document of the project whose events come from the same source.</summary>
    private async Task<World> AnotherEventsDocumentAsync(World w)
    {
        await using var db = Context();
        var template = await db.Documents.Where(d => d.Id == w.Doc.DocumentId).Select(d => d.TemplateId).SingleAsync();
        var document = new Document(w.Doc.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow, template);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(w.Doc.PeriodKey, instance, document.Id, w.Doc.TableDefId, DateTime.UtcNow));
        db.DocumentSheets.Add(new DocumentSheet(document.Id, w.Doc.SheetDefId));
        var columns = await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId).ToListAsync();
        db.SourceEventMaps.Add(SourceEventMap.Create(
            w.SourceId, document.Id, await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == w.Doc.TableDefId),
            [
                new(columns.Single(c => c.Code == "D_START"), SourceEventMap.StartAttribute),
                new(columns.Single(c => c.Code == "D_END"), SourceEventMap.EndAttribute),
                new(columns.Single(c => c.Id == w.Doc.ColumnDefIds[0]), SourceEventMap.NameAttribute),
                new(columns.Single(c => c.Id == w.ColumnId), "Volume"),
            ],
            SourceEventVolumeMode.EventAttribute));
        await db.SaveChangesAsync();
        return w with { Doc = w.Doc with { DocumentId = document.Id, TableInstanceId = instance } };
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

    private EcrApiFactory BusyHost(World w, BusyRow busy, Looks? commands = null, RowsSource? rows = null, string mode = "Database", IInterceptor? also = null) => new(sql)
    {
        Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = mode, [SourceRefreshSettings.ReuseMinutesKey] = commands is null ? "2" : "60" },
        ExtraServices = services =>
        {
            if (commands is not null)
            {
                services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(commands));
            }

            if (also is not null)
            {
                services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(also));
            }

            services.RemoveAll<IExternalDataSource>();
            services.AddSingleton<IExternalDataSource>(rows ?? new RowsSource(w.SourceName, refuses: false));
            services.RemoveAll<ICollectionRunner>();
            services.AddScoped<ICollectionRunner>(sp => new Runner(new Source { Value = 7m }, sp.GetRequiredService<EcrDbContext>()));
            var real = services.Last(s => s.ServiceType == typeof(ICellPatcher));
            services.AddScoped(sp => BusyPatcher.Over(
                (ICellPatcher)(real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)), busy));
        },
    };

    /// <summary>Counts the commands with a text; without one - the looks at the jobs of a target.</summary>
    private sealed class Looks(string text = "ecr:source-job-lookup") : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(text, StringComparison.Ordinal))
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

        /// <summary>The only table instance whose rows are edited; <c>null</c> - all.</summary>
        public long? Only { get; init; }

        /// <summary>The sheet does not take the value: nobody edits the row, and trying again is of no use.</summary>
        public bool Refuses { get; init; }

        /// <summary>How many writes have met the edit.</summary>
        public int Times => Volatile.Read(ref _times);

        /// <summary>Done when the first write meets the edit, before it is answered.</summary>
        public Action? AtFirst { get; init; }

        public void Release() => _free = true;

        public bool TryMeet()
        {
            if (_free)
            {
                return false;
            }

            if (Interlocked.Increment(ref _times) == 1)
            {
                AtFirst?.Invoke();
            }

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
            if (_row.Only is { } only
                && !(args ?? []).Any(a => a is long id && id == only || a is IReadOnlyList<IntegrationInstanceWrite> w && w.Any(x => x.TableInstanceId == only)))
            {
                return targetMethod!.Invoke(_inner, args);
            }

            foreach (var argument in args ?? [])
            {
                switch (argument)
                {
                    case IReadOnlyList<IntegrationCellValue> { Count: > 0 } cells when _row.TryMeet():
                        return Task.FromResult(Answer(cells.Select(c => c.RowKey)));
                    case IReadOnlyList<IntegrationRowUpsert> { Count: > 0 } rows when _row.TryMeet():
                        return Task.FromResult(Answer(rows.Select(r => r.RowKey)));
                    case IReadOnlyList<IntegrationInstanceWrite> { Count: > 0 } writes when _row.TryMeet():
                        return Task.FromResult<IReadOnlyList<IntegrationBatchOutcome>>(
                            [.. writes.Select(x => new IntegrationBatchOutcome(Answer(x.Cells.Select(c => c.RowKey)), null))]);
                }
            }

            return targetMethod!.Invoke(_inner, args);
        }

        private IntegrationWriteResult Answer(IEnumerable<string> rows)
        {
            List<string> cells = [.. rows.Select(r => $"{r}:V")];
            return _row.Refuses ? new(0, cells) : new(0, [], WriteConflicts: cells);
        }
    }
}
