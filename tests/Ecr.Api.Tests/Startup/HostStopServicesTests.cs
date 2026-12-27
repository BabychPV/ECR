// tests/Ecr.Api.Tests/Startup/HostStopServicesTests.cs
using System.Diagnostics;
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The service stops while the statement of a background service, not of a job, does not end. The token of such a service is cancelled on the
/// thread that stops the host, so a statement whose cancellation has to wait for its end would hold the whole stop (<see cref="HostStopLimitTests"/>).
/// </summary>
/// <remarks>
/// The statements are those of the product. They send nothing before they are done, and such a statement is cancelled at once. Mutation: let the
/// work on the login attempts send a message first (<c>RAISERROR ... WITH NOWAIT</c> before its <c>DELETE</c>) - red.
/// </remarks>
[Collection("SqlServer")]
public sealed class HostStopServicesTests(SqlServerFixture sql)
{
    private const int ShutdownSeconds = 8;

    /// <summary>The statement stands for this long at most: far longer than the stop may take.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-host-stop-limit")]
    [InlineData(Work.WaitingRecalculations)]
    [InlineData(Work.LoginAttempts)]
    [InlineData(Work.MarksOfDocuments)]
    public async Task The_service_stops_within_its_limit_while_a_background_service_waits_for_its_statement(Work work)
    {
        var start = new WorkStart(work);
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string>
            {
                ["Jobs:ShutdownTimeoutSeconds"] = ShutdownSeconds.ToString(CultureInfo.InvariantCulture),
                [RecalcOutboxService.IntervalKey] = "1",
            },
            ExtraServices = services =>
            {
                services.AddSingleton(start);
                services.AddHostedService<WorkService>();
            },
        };
        var host = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = host.ApplicationStopped.Register(() => ended.TrySetResult()).ConfigureAwait(true);

        await using var holder = new SqlConnection(sql.ConnectionString);
        await holder.OpenAsync().ConfigureAwait(true);
        await using var held = await holder.BeginTransactionAsync().ConfigureAwait(true);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = (SqlTransaction)held;

            // The marks are read without locks, only a change of the table itself keeps such a statement waiting.
            hold.CommandText = work switch
            {
                Work.WaitingRecalculations => "SELECT COUNT(*) FROM itg.RecalcOutbox WITH (TABLOCKX, HOLDLOCK);",
                Work.LoginAttempts => "SELECT COUNT(*) FROM sec.LoginAttempt WITH (TABLOCKX, HOLDLOCK);",
                _ => "ALTER TABLE itg.DocumentRecalcMark SET (LOCK_ESCALATION = DISABLE);",
            };
            await hold.ExecuteNonQueryAsync().ConfigureAwait(true);
        }

        TimeSpan stopped;
        try
        {
            start.Go.TrySetResult();
            await UntilSomebodyWaitsForAsync(holder.ServerProcessId).ConfigureAwait(true);

            var watch = Stopwatch.StartNew();
            host.StopApplication();
            await Task.WhenAny(ended.Task, Task.Delay(Longest)).ConfigureAwait(true);
            stopped = watch.Elapsed;
        }
        finally
        {
            await held.RollbackAsync().ConfigureAwait(true);
        }

        await ended.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
        Assert.True(
            stopped < TimeSpan.FromSeconds(ShutdownSeconds * 2),
            $"{work}: the host stopped after {stopped.TotalSeconds:0.0} s, its limit is {ShutdownSeconds} s.");
    }

    private async Task UntilSomebodyWaitsForAsync(int session)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @session;";
        command.Parameters.AddWithValue("@session", session);
        var watch = Stopwatch.StartNew();
        while ((int)(await command.ExecuteScalarAsync().ConfigureAwait(false))! == 0)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), "No statement of the service waits, so nothing is proven.");
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>What the background service is doing.</summary>
    public enum Work
    {
        /// <summary><see cref="RecalcOutboxService"/> itself: it looks every second here.</summary>
        WaitingRecalculations,

        /// <summary>What <see cref="LoginAttemptRetentionService"/> does five minutes after the start, and then every hour.</summary>
        LoginAttempts,

        /// <summary>What <see cref="DocumentRecalcMarkSweeper"/> does every minute.</summary>
        MarksOfDocuments,
    }

    private sealed record WorkStart(Work Work)
    {
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Does the work of a service of the product at once, on the token its own service would give it.</summary>
    private sealed class WorkService(IServiceScopeFactory scopes, WorkStart start) : BackgroundService
    {
        /// <inheritdoc />
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await start.Go.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            if (start.Work == Work.LoginAttempts)
            {
                await new LoginAttemptPurger(services.GetRequiredService<EcrDbContext>(), services.GetRequiredService<IClock>())
                    .PurgeAsync(stoppingToken).ConfigureAwait(false);
            }
            else if (start.Work == Work.MarksOfDocuments)
            {
                await DocumentRecalcMarkSweeper.SweepOnceAsync(services, DocumentRecalcMarkSweeper.StaleAfter, logger: null, stoppingToken)
                    .ConfigureAwait(false);
            }
        }
    }
}
