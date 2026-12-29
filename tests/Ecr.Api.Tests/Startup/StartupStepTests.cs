using System.Data.Common;
using Ecr.Api.Startup;
using Ecr.Api.Tests.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Startup;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Startup;

/// <summary>
/// F347: the database does not answer for long while the service starts. A step it can serve without is left out with a warning, a step it needs runs again.
/// </summary>
/// <remarks>
/// Mutations: <c>TryAsync</c> catches only <c>SqlException</c>, as before - the cases with the repeats of EF are red; a step called without
/// <c>TryAsync</c> / <c>NeedAsync</c> - its case of <see cref="The_service_starts_when_the_database_goes_away_during_a_step"/> is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F347")]
public sealed class StartupStepTests(SqlServerFixture sql)
{
    /// <summary>The whole start, with one command of the step failing the way EF fails after its repeats.</summary>
    /// <param name="marker">Text that only commands of the step have before this one (for the seed: a command of the seed of the test host).</param>
    /// <param name="log">What the start says about it.</param>
    [Theory]
    [InlineData("compatibility_level", "during 'check of the database schema'")]
    [InlineData("create_date AS Value", "during 'seed'")]
    [InlineData("[IsBootstrapAdmin] = ", "during 'bootstrap administrator'")]
    [InlineData("[itg].[JobProgress]", "left out - the jobs the previous process left behind")]
    [InlineData("UNION ALL", "left out - warming of the metadata cache")]
    public void The_service_starts_when_the_database_goes_away_during_a_step(string marker, string log)
    {
        var away = new AwayOnce(marker);
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(away)),
        };

        using var client = app.CreateClient();

        Assert.True(away.Met, "No command of the step was seen: the test shows nothing.");
        Assert.Contains(app.ServerLog, line => line.Contains(log, StringComparison.Ordinal));
    }

    /// <summary>What a start could not do is done by the sweep of the service later, once.</summary>
    [Fact]
    public async Task Jobs_left_behind_are_tried_again_by_the_service()
    {
        var works = false;
        var status = new LeftBehindJobsStatus();
        var log = new Lines();
        var progress = Substitute.For<IJobProgressStore>();
        progress.FailStaleAsync(default!, default, default).ReturnsForAnyArgs(_ => works ? Task.FromResult(0) : Task.FromException<int>(Gone()));
        await using var provider = Services(sql.ConnectionString, retries: false, s => s.AddSingleton(status).AddSingleton(progress).AddLogging());

        Assert.False(await LeftBehindJobsStartupStep.RunAsync(provider, log, CancellationToken.None));
        Assert.Equal(LogLevel.Warning, Assert.Single(log.Written).Level);
        Assert.Equal(1, status.Attempts);

        works = true;
        await LeftBehindJobsStartupStep.RetryAsync(provider, CancellationToken.None);
        Assert.Equal(0, status.Attempts);

        progress.ClearReceivedCalls();
        await LeftBehindJobsStartupStep.RetryAsync(provider, CancellationToken.None);
        Assert.Empty(progress.ReceivedCalls());
    }

    /// <summary>
    /// Another server has ended a minute before this one started, and does not come back. The start leaves its waiting job alone, the sweep closes it later
    /// and queues it again, or tries again when that fails.
    /// </summary>
    /// <remarks>
    /// Mutations: the sweep does not queue what it has closed - the job is in no queue: red; it does not remember that it failed - the next sweep closes
    /// nothing, so it does nothing: red.
    /// </remarks>
    [Fact]
    public async Task A_job_of_another_server_is_queued_when_the_sweep_has_closed_it()
    {
        var now = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(_ => now);
        var key = $"{nameof(IRecalculationJob)}~doc{Random.Shared.NextInt64(1_000_000_000, 9_000_000_000)}-p202610-auto~";
        var (id, code) = (key + Guid.NewGuid().ToString("N"), typeof(IRecalculationJob).FullName!);
        var queued = new List<string>();
        var works = false;
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        scheduler.EnqueueCoalescedDelayedAsync<IRecalculationJob>(default!, default, default, default, default).ReturnsForAnyArgs(async call =>
        {
            Assert.True(works, "refused");
            var newId = $"{nameof(IRecalculationJob)}~{call.ArgAt<string>(0)}~{Guid.NewGuid():N}";
            await using var queue = sql.CreateContext();
            await new QuartzDelayedJobStore(queue).SaveAsync(newId, code, "{}", now, null, now, CancellationToken.None);
            queued.Add(newId);
            return newId;
        });

        var status = new LeftBehindJobsStatus();
        await using var provider = Services(sql.ConnectionString, retries: false, s => s
            .AddSingleton(clock).AddSingleton(scheduler).AddSingleton(status).AddLogging()
            .AddScoped<IJobProgressStore>(p => new JobProgressStore(p.GetRequiredService<EcrDbContext>()))
            .AddScoped<QuartzDelayedJobStore>());
        await using var db = sql.CreateContext();
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
        await new JobProgressStore(db).QueueAsync(id, code, now.AddMinutes(-1), CancellationToken.None);
        await db.JobProgresses.Where(p => p.JobId == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.InstanceId, "other-server/api/1"));
        await new QuartzDelayedJobStore(db).SaveAsync(id, code, "{}", now, null, now, CancellationToken.None);

        Assert.True(await LeftBehindJobsStartupStep.RunAsync(provider, new Lines(), CancellationToken.None));
        Assert.Equal("Queued", await db.JobProgresses.Where(p => p.JobId == id).Select(p => p.State).SingleAsync());

        now = now.AddMinutes(5);
        Assert.True((await SweepAsync()).Jobs >= 1);
        Assert.Equal(1, status.Attempts);
        Assert.Equal([id], await StoredAsync());

        works = true;
        Assert.Equal(0, (await SweepAsync()).Jobs);
        Assert.Equal(0, status.Attempts);
        Assert.StartsWith(key, Assert.Single(queued), StringComparison.Ordinal);
        Assert.Equal(queued, await StoredAsync());
        await db.PendingDelayedJobs.ExecuteDeleteAsync();

        async Task<SweepOutcome> SweepAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            return await RecurringScheduleService.SweepOnceAsync(scope.ServiceProvider, purge: false, CancellationToken.None);
        }

        Task<List<string>> StoredAsync() => db.PendingDelayedJobs.Select(p => p.JobId).ToListAsync();
    }

    /// <summary>The steps that are not needed, each on a database that cannot be opened.</summary>
    /// <param name="step">The step.</param>
    /// <param name="retries">EF repeats and then throws its own exception, as in the service.</param>
    [Theory]
    [InlineData("jobs", false)]
    [InlineData("jobs", true)]
    [InlineData("views", true)]
    [InlineData("warmup", true)]
    public async Task A_step_the_service_can_do_without_does_not_stop_the_start(string step, bool retries)
    {
        var missing = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = $"EcrTest_missing_{Guid.NewGuid():N}" };
        var log = new Lines();
        var generator = Substitute.For<IReportViewGenerator>();
        generator.GenerateAllAsync(default, default).ReturnsForAnyArgs(Task.FromException(Gone()));
        await using var provider = Services(missing.ConnectionString, retries, s =>
        {
            s.AddScoped<MetadataWarmup>().AddSingleton(Substitute.For<IMetadataCache>()).AddSingleton(generator);
            if (step == "jobs") // without a scheduler the views are made in the start itself
            {
                s.AddScoped<QuartzDelayedJobStore>().AddSingleton(Substitute.For<IBackgroundJobScheduler>());
            }
        });

        var done = await (step switch
        {
            "jobs" => LeftBehindJobsStartupStep.RunAsync(provider, log, CancellationToken.None),
            "views" => StartupSequence.QueueReportViewsAsync(provider, log, CancellationToken.None),
            _ => StartupSequence.WarmUpMetadataAsync(provider, log, CancellationToken.None),
        });

        Assert.False(done);
        var line = Assert.Single(log.Written);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("The start goes on.", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_needed_step_runs_again_until_the_database_answers_and_gives_up_at_last()
    {
        await using var provider = Services(sql.ConnectionString, retries: false, _ => { });
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var runs = 0;

        await StartupStep.NeedAsync(db, new Lines(), "step", () => ++runs < 4 ? Task.FromException(Gone()) : Task.CompletedTask, _ => Task.CompletedTask);
        Assert.Equal(4, runs);

        Assert.Equal(10, await RunsBeforeAsync<RetryLimitExceededException>(Gone()));

        // Not the database: waiting would not help.
        Assert.Equal(1, await RunsBeforeAsync<InvalidOperationException>(new InvalidOperationException("wrong schema")));

        async Task<int> RunsBeforeAsync<TException>(Exception error)
            where TException : Exception
        {
            var count = 0;
            await Assert.ThrowsAsync<TException>(() => StartupStep.NeedAsync(
                db,
                new Lines(),
                "step",
                () =>
                {
                    count++;
                    return Task.FromException(error);
                },
                _ => Task.CompletedTask));
            return count;
        }
    }

    private static RetryLimitExceededException Gone() => new("the repeats are over", TransientDatabaseFailureMappingTests.Sql(4060));

    private static ServiceProvider Services(string connectionString, bool retries, Action<IServiceCollection> more)
    {
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc));
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddScoped(_ => new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(
            connectionString,
            o =>
            {
                if (retries)
                {
                    o.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), errorNumbersToAdd: null);
                }
            }).Options));
        more(services);
        return services.BuildServiceProvider();
    }

    private sealed class AwayOnce(string marker) : DbCommandInterceptor
    {
        private int met;

        public bool Met => Volatile.Read(ref met) > 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Meet(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Meet(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Meet(DbCommand command)
        {
            if (command.CommandText.Contains(marker, StringComparison.Ordinal) && Interlocked.Exchange(ref met, 1) == 0)
            {
                throw Gone();
            }
        }
    }

    private sealed class Lines : ILogger
    {
        public List<(LogLevel Level, string Text)> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Written.Add((logLevel, formatter(state, exception)));
    }
}
