using System.Data.Common;
using System.Net;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// One job reads the events of a source for everybody. A refresh is done when that job has read ITS month and written ITS document, not when a job
/// of the source has ended well.
/// </summary>
public sealed partial class SourceRefreshTests
{
    private static readonly DateTime February = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A person has collected February with dates: the job waits, or runs, or waits to come again after a row that was being changed. A refresh of
    /// January does not take its end for its own.
    /// </summary>
    [Theory]
    [InlineData("repeat", "Database")]
    [InlineData("waiting", "Database")]
    [InlineData("running", "Database")]
    [InlineData("waiting", "Quartz")]
    [Trait("AC", "AC-2")]
    public async Task Refresh_reads_its_month_though_a_job_for_another_month_is_there(string there, string mode)
    {
        var w = await RowsWorldAsync(events: true);
        var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rows = new RowsSource(w.SourceName, refuses: false)
        {
            BeforeEvents = query =>
            {
                if (there != "running" || query.FromUtc != February)
                {
                    return Task.CompletedTask;
                }

                reads.TrySetResult();
                return goOn.Task;
            },
        };
        using var app = BusyHost(w, new BusyRow(free: true), rows: rows, mode: mode);
        using var approver = await SignInAsync(app, w.Approver);
        await DatedAsync(app, w, there switch { "repeat" => TimeSpan.FromMinutes(10), "running" => TimeSpan.Zero, _ => TimeSpan.FromSeconds(8) }, there == "repeat");
        await using var db = Context();
        if (there == "running")
        {
            await reads.Task.WaitAsync(Deadline);
        }

        await PostAsync(approver, w, HttpStatusCode.Accepted);
        if (there == "running")
        {
            // The refresh has looked at the jobs of the source and waits.
            await UntilAsync(async () => await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM itg.JobProgress
                 WHERE TargetKey LIKE {RefreshOf(w)} AND [State] = 'Queued' AND JSON_QUERY(Payload, '$.awaited') LIKE '%source-events-%'
                """).SingleAsync() == 1);
            goOn.SetResult();
        }

        await UntilAsync(async () => await StateAsync(approver, w) is not { } state || state.GetProperty("state").GetString() == "Failed");
        Assert.Null(await StateAsync(approver, w));
        Assert.Equal([3m, 4m], await NumbersAsync(db, w));
    }

    /// <summary>
    /// The run of everything met a row that was being changed, and a run for February waits, or comes later: the values of January come with that
    /// job, not with the next run of everything.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-2")]
    public async Task Repeat_of_a_run_of_everything_is_not_lost_in_a_run_for_another_month(bool datedFirst)
    {
        var w = await RowsWorldAsync(events: true);
        EcrApiFactory? host = null;
        var busy = new BusyRow
        {
            AtFirst = () =>
            {
                if (datedFirst)
                {
                    Wait(() => DatedAsync(host!, w, TimeSpan.FromMinutes(10)));
                }
            },
        };
        using var app = host = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await using var db = Context();
        var events = EventsOf(w);
        try
        {
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(async () => busy.Times > 0 && await RepeatWaitsAsync(db, events));
            if (!datedFirst)
            {
                await DatedAsync(app, w, TimeSpan.FromMinutes(10));
            }
        }
        finally
        {
            busy.Release();
        }

        await UntilAsync(async () =>
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.JobProgress SET AvailableAt = SYSUTCDATETIME() WHERE [State] = 'Queued' AND TargetKey = {events} AND AvailableAt > SYSUTCDATETIME()");
            return await JobsAsync(db, RefreshOf(w)) == 0;
        });
        Assert.Equal([3m, 4m], await NumbersAsync(db, w));
        Assert.Null(await StateAsync(approver, w));
    }

    /// <summary>
    /// The run ended well but owes the values to its repeat, and that one failed, or is gone, before the refresh looked again: the values are not in
    /// the sheet, so the refresh is not done and names the source. A repeat owed to another document is no concern of this one.
    /// </summary>
    [Theory]
    [InlineData("failed")]
    [InlineData("gone")]
    [InlineData("of another document")]
    [Trait("AC", "AC-2")]
    public async Task Repeat_that_failed_before_the_refresh_looked_is_a_failure_of_the_refresh(string repeat)
    {
        var w = await RowsWorldAsync(events: true);
        var mine = repeat != "of another document";
        var other = mine ? w : await AnotherEventsDocumentAsync(w);
        var refresh = RefreshOf(w);
        var busy = new BusyRow { Only = other.Doc.TableInstanceId, AtFirst = () => Wait(() => PutOffAsync(refresh)) };
        using var app = BusyHost(w, busy);
        using var approver = await SignInAsync(app, w.Approver);
        await using var db = Context();
        var events = EventsOf(w);
        try
        {
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(async () => busy.Times > 0 && await RepeatWaitsAsync(db, events)
                                         && await db.Database.ExecuteSqlAsync(repeat == "gone"
                                             ? (FormattableString)$"DELETE itg.JobProgress WHERE [State] = 'Queued' AND TargetKey = {events}"
                                             : $"UPDATE itg.JobProgress SET [State] = 'Failed' WHERE [State] = 'Queued' AND TargetKey = {events}") == 1);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.JobProgress SET AvailableAt = SYSUTCDATETIME() WHERE [State] = 'Queued' AND TargetKey LIKE {refresh}"));
            await UntilAsync(async () => await JobsAsync(db, refresh) == 0);

            var state = await StateAsync(approver, w);
            (string?, string?) expected = mine ? ("Failed", w.SourceName) : (null, null);
            Assert.Equal(expected, (state?.GetProperty("state").GetString(), state?.GetProperty("sources").GetString()));
        }
        finally
        {
            busy.Release();
        }

        if (mine)
        {
            // The screen that has shown the failure looks while the next refresh works, and shows no failure when it is done.
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            Assert.NotEqual("Failed", (await StateAsync(approver, w))?.GetProperty("state").GetString());
            await EndedAsync(db, w);
            Assert.Null(await StateAsync(approver, w));
        }

        Assert.Equal([3m, 4m], await NumbersAsync(db, w));
    }

    /// <summary>
    /// The queue in memory has the same rules: the refresh waits for the row that is being changed and ends with its value. That queue starts a job at
    /// once: one put in before its row in the journal is committed would leave the row "Queued" for good. The slow commit shows it.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-2")]
    public async Task Row_being_changed_holds_the_refresh_in_the_queue_in_memory_too()
    {
        var w = await RowsWorldAsync(events: true);
        var busy = new BusyRow();
        using var app = BusyHost(w, busy, mode: "Quartz", also: new SlowCommit());
        using var approver = await SignInAsync(app, w.Approver);
        try
        {
            await PostAsync(approver, w, HttpStatusCode.Accepted);
            await UntilAsync(() => Task.FromResult(busy.Times > 1));
            var held = await StateAsync(approver, w);
            Assert.NotNull(held);
            Assert.NotEqual("Failed", held.Value.GetProperty("state").GetString());
        }
        finally
        {
            busy.Release();
        }

        await UntilAsync(async () => await StateAsync(approver, w) is not { } state || state.GetProperty("state").GetString() == "Failed");
        Assert.Null(await StateAsync(approver, w));
        await using var db = Context();
        Assert.Equal([3m, 4m], await NumbersAsync(db, w));
        var jobs = EventsOf(w) + "~%";
        Assert.Equal(0, await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS [Value] FROM itg.JobProgress WHERE JobId LIKE {jobs} AND [State] IN ('Queued', 'Running')").SingleAsync());
    }

    private static string EventsOf(World w) => DbBackgroundJobScheduler.TargetKeyOf<ISourceEventSyncJob>(SourceEventSyncTarget.Of(w.SourceId));

    /// <summary>The run is over and the next one of the source waits.</summary>
    private static async Task<bool> RepeatWaitsAsync(EcrDbContext db, string events)
        => await db.Database.SqlQuery<int>($"""
            SELECT ISNULL(SUM(IIF([State] = 'Queued', 1, 100)), 0) AS [Value] FROM itg.JobProgress WHERE TargetKey = {events} AND [State] IN ('Queued', 'Running')
            """).SingleAsync() == 1;

    /// <summary>The events of February only, as a person collects them with dates; as a repeat - after a row of February that was being changed.</summary>
    private static async Task DatedAsync(EcrApiFactory app, World w, TimeSpan delay, bool repeat = false)
    {
        using var scope = app.Services.CreateScope();
        var request = new SourceEventSyncRequest(w.SourceId, February, February.AddDays(28));
        await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedDelayedAsync<ISourceEventSyncJob>(
            SourceEventSyncTarget.Of(w.SourceId),
            repeat ? request with { Repeat = 1, Busy = [new SourceEventBusyRows(w.Doc.DocumentId, 202602)] } : request,
            delay, CancellationToken.None);
    }

    /// <summary>The refresh looks again only when the test lets it.</summary>
    private async Task PutOffAsync(string refresh)
    {
        await using var db = Context();
        await UntilAsync(async () => await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.JobProgress SET AvailableAt = DATEADD(HOUR, 1, SYSUTCDATETIME()) WHERE [State] = 'Queued' AND TargetKey LIKE {refresh}") == 1);
    }

    private sealed class SlowCommit : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await Task.Delay(500, cancellationToken);
            return result;
        }
    }

    /// <summary>For a place that cannot wait asynchronously.</summary>
    private static void Wait(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();
}
