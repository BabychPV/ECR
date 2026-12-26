// tests/Ecr.Api.Tests/Startup/HostStopLimitTests.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Quartz;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The service stops within its own limit (<c>Jobs:ShutdownTimeoutSeconds</c>) while a job runs a long statement.
/// </summary>
/// <remarks>
/// A statement that has sent its first packet and has no result yet is read synchronously by SqlClient, under the lock that
/// <c>SqlCommand.Cancel</c> needs: cancelling the token of such a job waits for the end of the statement. The generation of the report views
/// is one. The thread that stopped the host cancelled the job itself and waited with it, and Quartz waits for its jobs without a limit.
/// The database is shared: a host also runs what other classes have left, so the jobs of the test have a type of their own.
/// </remarks>
[Collection("SqlServer")]
public sealed class HostStopLimitTests(SqlServerFixture sql)
{
    private const int ShutdownSeconds = 15;

    /// <summary>Longer than the limit of the host and the time a busy machine needs on top of it.</summary>
    private const int StatementSeconds = 60;

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-host-stop-limit")]
    [InlineData("Quartz", Place.Body)]
    [InlineData("Database", Place.Body)]
    [InlineData("Quartz", Place.BeforeBody)]
    [InlineData("Database", Place.AfterSettle)]
    public async Task The_service_stops_within_its_limit_while_a_job_runs_a_statement_that_cannot_be_cancelled(string queue, Place place)
    {
        var work = new StandingWork(sql.ConnectionString, place);
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string>
            {
                ["Jobs:Queue:Mode"] = queue,
                ["Jobs:ShutdownTimeoutSeconds"] = ShutdownSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            ExtraServices = services =>
            {
                services.AddSingleton(work);
                services.AddScoped<OwnScope>();
                services.AddScoped<StandingJob>();
                if (place == Place.BeforeBody)
                {
                    services.AddScoped<IMaintenanceWindow, StandingWindow>();
                }
            },
        };

        string[] rows = [];
        TimeSpan stopped;
        TimeSpan? otherCancelled;
        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var jobs = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();
                rows =
                [
                    await jobs.EnqueueAsync<StandingJob>(null, CancellationToken.None).ConfigureAwait(true),
                    await jobs.EnqueueAsync<StandingJob>(null, CancellationToken.None).ConfigureAwait(true),
                ];
            }

            await work.StatementRuns.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
            await work.OtherRuns.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);

            var host = app.Services.GetRequiredService<IHostApplicationLifetime>();
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = host.ApplicationStopped.Register(() => ended.TrySetResult()).ConfigureAwait(true);
            work.Watch.Start();
            host.StopApplication();
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(true);
            stopped = work.Watch.Elapsed;
            otherCancelled = work.OtherCancelled;
        }
        finally
        {
            await work.EndStatementAsync().ConfigureAwait(true);

            // The host of the next test must not take them over.
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.JobProgresses.Where(j => rows.Contains(j.JobId)).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        var text = $"{queue}, {place}: the host stopped after {stopped.TotalSeconds:0.0} s, its limit is {ShutdownSeconds} s; "
            + $"the other job was cancelled after {otherCancelled?.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? "-"} s.";
        Assert.True(stopped < TimeSpan.FromSeconds(ShutdownSeconds * 2), text);
        Assert.True(otherCancelled < TimeSpan.FromSeconds(ShutdownSeconds), text);

        // What went wrong while the other job was cancelled, and which job was left behind: both are in the log.
        var log = string.Join('\n', app.ServerLog);
        Assert.True(log.Contains(CallbackFault, StringComparison.Ordinal), $"The fault of the callback is not in the log. {text}\n{log}");
        var left = app.ServerLog.Where(l => l.Contains("The service stops while", StringComparison.Ordinal)).ToArray();
        Assert.True(
            queue == "Quartz" ? left.Length == 1 && rows.Count(r => left[0].Contains(r, StringComparison.Ordinal)) == 1 : left.Length == 0,
            $"The log about jobs of Quartz that were left behind: {string.Join(" | ", left)}. The jobs of the test: {string.Join(", ", rows)}. {text}");
    }

    /// <summary>
    /// A job of a schedule that fires while the service stops. It would start after the running jobs have got their cancellation, get none, and
    /// be cut off with the process.
    /// </summary>
    /// <remarks>Queue in the database: the worker uses the whole limit, and the schedules go on firing meanwhile.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-host-stop-limit")]
    public async Task A_schedule_that_fires_while_the_service_stops_starts_no_job_that_is_cut_off()
    {
        const string Tick = "fx-host-stop-tick";
        var work = new StandingWork(sql.ConnectionString, Place.Body);
        var ticks = new Ticks(work.Watch);
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string>
            {
                ["Jobs:Queue:Mode"] = "Database",
                ["Jobs:ShutdownTimeoutSeconds"] = ShutdownSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            ExtraServices = services =>
            {
                services.AddSingleton(work);
                services.AddSingleton(ticks);
                services.AddScoped<OwnScope>();
                services.AddScoped<StandingJob>();
                services.AddScoped<TickJob>();
            },
        };

        string[] rows = [Tick];
        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                rows =
                [
                    Tick,
                    await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>()
                        .EnqueueAsync<StandingJob>(null, CancellationToken.None).ConfigureAwait(true),
                ];
            }

            await work.StatementRuns.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);

            // The test host lets no cron trigger fire, so the schedule is a simple trigger.
            var quartz = await app.Services.GetRequiredService<ISchedulerFactory>().GetScheduler().ConfigureAwait(true);
            await quartz.ScheduleJob(
                JobBuilder.Create<QuartzJobAdapter>().WithIdentity(Tick)
                    .UsingJobData(QuartzJobScheduler.JobCodeKey, typeof(TickJob).FullName!)
                    .UsingJobData(QuartzJobScheduler.PayloadKey, "null")
                    .UsingJobData(QuartzJobScheduler.RecurringKey, "1").Build(),
                TriggerBuilder.Create().StartNow().WithSimpleSchedule(s => s.WithInterval(TimeSpan.FromMilliseconds(500)).RepeatForever()).Build())
                .ConfigureAwait(true);
            await ticks.First.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);

            var host = app.Services.GetRequiredService<IHostApplicationLifetime>();
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = host.ApplicationStopped.Register(() => ended.TrySetResult()).ConfigureAwait(true);
            work.Watch.Start();
            host.StopApplication();
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(true);

            var cut = ticks.Started.Where(t => !t.Cancelled).Select(t => $"{t.At.TotalSeconds:0.0} s").ToArray();
            Assert.True(
                cut.Length == 0,
                $"The host stopped after {work.Watch.Elapsed.TotalSeconds:0.0} s; jobs that got no cancellation started after: {string.Join(", ", cut)}.");
        }
        finally
        {
            ticks.End.TrySetResult();
            await work.EndStatementAsync().ConfigureAwait(true);
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.JobProgresses.Where(j => rows.Contains(j.JobId)).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    private const string CallbackFault = "fault of the callback of the test";

    /// <summary>Where the statement stands.</summary>
    public enum Place
    {
        /// <summary>In the job itself.</summary>
        Body,

        /// <summary>In what the adapter of Quartz reads before the job.</summary>
        BeforeBody,

        /// <summary>In the clean-up that the job has handed to the worker.</summary>
        AfterSettle,
    }

    /// <summary>The two jobs of the test.</summary>
    private sealed class StandingWork(string connectionString, Place place)
    {
        private int jobs;
        private int reads;
        private int session;

        public Stopwatch Watch { get; } = new();

        /// <summary>The statement runs, and its first packet has been read.</summary>
        public TaskCompletionSource StatementRuns { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OtherRuns { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan? OtherCancelled { get; private set; }

        public Task RunAsync(IJobLeaseContext? lease, CancellationToken ct)
        {
            if (place == Place.BeforeBody || Interlocked.Increment(ref jobs) > 1)
            {
                return OtherAsync(ct);
            }

            if (place == Place.Body)
            {
                return StatementAsync(ct);
            }

            Assert.True(lease?.TryRunAfterSettle(StatementAsync));
            return Task.CompletedTask;
        }

        public Task ReadAsync(CancellationToken ct)
            => Interlocked.Increment(ref reads) == 1 ? StatementAsync(ct) : Task.CompletedTask;

        /// <summary>Ends the statement of the job that the host has left behind.</summary>
        public async Task EndStatementAsync()
        {
            if (Volatile.Read(ref session) is not (> 0 and var id))
            {
                return;
            }

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE session_id = {id} AND program_name = N'{nameof(HostStopLimitTests)}') KILL {id};";
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        private async Task StatementAsync(CancellationToken ct)
        {
            var own = new SqlConnectionStringBuilder(connectionString) { ApplicationName = nameof(HostStopLimitTests), Pooling = false };
            await using var connection = new SqlConnection(own.ConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref session, connection.ServerProcessId);

            // The message is handled by the thread that reads on, so the statement is past its first packet from here on.
            connection.InfoMessage += (_, _) => StatementRuns.TrySetResult();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = StatementSeconds * 2;
            command.CommandText = $"SET NOCOUNT ON; RAISERROR(N'first packet', 0, 1) WITH NOWAIT; WAITFOR DELAY '00:{StatementSeconds / 60:00}:{StatementSeconds % 60:00}'; SELECT 1;";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        }

        private async Task OtherAsync(CancellationToken ct)
        {
            // Callbacks run last first: the wait is registered before this one, or its end would take the callback away before it has run.
            var wait = Task.Delay(Timeout.InfiniteTimeSpan, ct);
            await using var registration = ct.Register(() =>
            {
                OtherCancelled = Watch.Elapsed;
                throw new InvalidOperationException(CallbackFault);
            }).ConfigureAwait(false);
            OtherRuns.TrySetResult();
            await wait.ConfigureAwait(false);
        }
    }

    /// <summary>Whether a scope runs a job of the test: its job is made before the maintenance window is read.</summary>
    private sealed class OwnScope
    {
        public bool IsOwn { get; set; }
    }

    private sealed class StandingJob : IBackgroundJob
    {
        private readonly StandingWork work;
        private readonly IServiceProvider services;

        public StandingJob(StandingWork work, IServiceProvider services, OwnScope scope)
        {
            this.work = work;
            this.services = services;
            scope.IsOwn = true;
        }

        /// <inheritdoc />
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => work.RunAsync(services.GetService<IJobLeaseContext>(), ct);
    }

    /// <summary>The adapter of Quartz reads the maintenance window before each job; only a job of the test stands there.</summary>
    private sealed class StandingWindow(StandingWork work, OwnScope scope) : IMaintenanceWindow
    {
        /// <inheritdoc />
        public async ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct)
        {
            if (scope.IsOwn)
            {
                await work.ReadAsync(ct).ConfigureAwait(false);
            }

            return null;
        }

        /// <inheritdoc />
        public void Invalidate()
        {
        }
    }

    private sealed class Ticks(Stopwatch watch)
    {
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The end of the test: no job stays behind in the test run.</summary>
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<TickRun> Started { get; } = new();

        public TickRun Start()
        {
            var run = new TickRun { At = watch.Elapsed };
            Started.Enqueue(run);
            First.TrySetResult();
            return run;
        }
    }

    private sealed class TickRun
    {
        public TimeSpan At { get; init; }

        public volatile bool Cancelled;
    }

    /// <summary>A job of a schedule: works until it is cancelled.</summary>
    private sealed class TickJob(Ticks ticks) : IBackgroundJob
    {
        /// <inheritdoc />
        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            var run = ticks.Start();
            try
            {
                await ticks.End.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                run.Cancelled = true;
                throw;
            }
        }
    }
}
