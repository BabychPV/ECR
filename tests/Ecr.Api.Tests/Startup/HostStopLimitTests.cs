// tests/Ecr.Api.Tests/Startup/HostStopLimitTests.cs
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The service stops within its own limit (<c>Jobs:ShutdownTimeoutSeconds</c>) while a job runs a long statement.
/// </summary>
/// <remarks>
/// A statement that has sent its first packet and has no result yet is read synchronously by SqlClient, under the lock that
/// <c>SqlCommand.Cancel</c> needs: cancelling the token of such a job waits for the end of the statement. The generation of the report views
/// is one. The thread that stopped the host cancelled the job itself and waited with it, and Quartz waits for its jobs without a limit.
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
    [InlineData("Quartz")]
    [InlineData("Database")]
    public async Task The_service_stops_within_its_limit_while_a_job_runs_a_statement_that_cannot_be_cancelled(string queue)
    {
        var work = new StandingWork(sql.ConnectionString);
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
                services.AddScoped<IReportViewsJob, StandingJob>();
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
                    await jobs.EnqueueAsync<IReportViewsJob>(new ReportViewsTask(0), CancellationToken.None).ConfigureAwait(true),
                    await jobs.EnqueueAsync<IReportViewsJob>(new ReportViewsTask(0), CancellationToken.None).ConfigureAwait(true),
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

        var text = $"{queue}: the host stopped after {stopped.TotalSeconds:0.0} s, its limit is {ShutdownSeconds} s; "
            + $"the other job was cancelled after {otherCancelled?.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? "-"} s.";
        Assert.True(stopped < TimeSpan.FromSeconds(ShutdownSeconds * 2), text);
        Assert.True(otherCancelled < TimeSpan.FromSeconds(ShutdownSeconds), text);
    }

    /// <summary>The two jobs of the test.</summary>
    private sealed class StandingWork(string connectionString)
    {
        private int jobs;
        private int session;

        public Stopwatch Watch { get; } = new();

        /// <summary>The statement runs, and its first packet has been read.</summary>
        public TaskCompletionSource StatementRuns { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OtherRuns { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan? OtherCancelled { get; private set; }

        public Task RunAsync(CancellationToken ct) => Interlocked.Increment(ref jobs) == 1 ? StatementAsync(ct) : OtherAsync(ct);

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
            await using var registration = ct.Register(() => OtherCancelled = Watch.Elapsed).ConfigureAwait(false);
            OtherRuns.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
    }

    private sealed class StandingJob(StandingWork work) : IReportViewsJob
    {
        /// <inheritdoc />
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => work.RunAsync(ct);
    }
}
