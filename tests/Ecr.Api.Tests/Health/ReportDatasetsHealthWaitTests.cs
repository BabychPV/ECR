// tests/Ecr.Api.Tests/Health/ReportDatasetsHealthWaitTests.cs
using System.Diagnostics;
using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Reporting;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// F78: while the report views are built, their definitions are locked, and the check <c>reportdatasets</c> reads exactly these. It
/// waited until the end of the build, and <c>/health/ready</c> with it. Now it gives up after about 2 s and says that the state is not
/// known at the moment: neither an error nor yellow, because nothing is broken. Longer than the longest build it is yellow after all.
/// </summary>
[Collection("SqlServer")]
public sealed class ReportDatasetsHealthWaitTests(SqlServerFixture sql)
{
    /// <summary>Far below the 30 s a command waits by default, far above the limit of the check.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);

    private static readonly HealthCheckContext Context = new()
    {
        Registration = new HealthCheckRegistration("reportdatasets", Substitute.For<IHealthCheck>(), null, null),
    };

    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_view_that_is_being_rebuilt_does_not_hold_the_check_and_is_no_fault()
    {
        var code = "HealthWait" + Guid.NewGuid().ToString("N")[..8];
        await AddDatasetAsync(code);
        try
        {
            Assert.DoesNotContain("not known at the moment", (await CheckAsync()).Description, StringComparison.Ordinal);

            await using (var builder = new SqlConnection(sql.ConnectionString))
            {
                await builder.OpenAsync();
                await using var transaction = (SqlTransaction)await builder.BeginTransactionAsync();
                await using (var alter = new SqlCommand($"ALTER VIEW rpt.ds_{code} AS {Body(code)}", builder, transaction))
                {
                    await alter.ExecuteNonQueryAsync();
                }

                var watch = Stopwatch.StartNew();
                var waiting = await CheckAsync();

                Assert.Contains("not known at the moment", waiting.Description, StringComparison.Ordinal);
                Assert.Equal(HealthStatus.Healthy, waiting.Status);
                Assert.True(watch.Elapsed < Soon, $"The check waited {watch.Elapsed.TotalSeconds:F1} s for the lock.");

                await transaction.RollbackAsync();
            }

            Assert.DoesNotContain("not known at the moment", (await CheckAsync()).Description, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync($"DROP VIEW IF EXISTS rpt.ds_{code}; UPDATE cfg.ReportDataset SET IsActive = 0 WHERE Code = N'{code}';");
        }
    }

    /// <summary>Only the time limit is "not known at the moment": any other failure of the query stays yellow.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Another_failure_of_the_query_stays_yellow()
    {
        var views = Substitute.For<IReportDatasetViewGenerator>();
        views.ViewStatesAsync(Arg.Any<CancellationToken>()).Returns(_ => FailAsync());

        var result = await CheckAsync(views);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.DoesNotContain("not known at the moment", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Not_known_for_longer_than_the_longest_build_is_yellow_and_every_time_is_in_the_log()
    {
        var noAnswer = await CommandTimeoutAsync();
        var known = false;
        var views = Substitute.For<IReportDatasetViewGenerator>();
        views.ViewStatesAsync(Arg.Any<CancellationToken>()).Returns(
            _ => known ? Task.FromResult<IReadOnlyList<DatasetViewState>>([]) : Task.FromException<IReadOnlyList<DatasetViewState>>(noAnswer));
        var clock = new ManualClock();
        var log = new Warnings();
        var check = Check(views, new ReportDatasetsUnknownSince(clock), log);

        async Task<HealthStatus> AfterAsync(TimeSpan step)
        {
            clock.Now += step;
            return (await check.CheckHealthAsync(Context, CancellationToken.None)).Status;
        }

        var half = ReportDatasetsUnknownSince.Limit / 2;
        Assert.Equal(HealthStatus.Healthy, await AfterAsync(TimeSpan.Zero));
        Assert.Equal(HealthStatus.Healthy, await AfterAsync(half));
        Assert.Equal(HealthStatus.Healthy, await AfterAsync(half));
        Assert.Equal(HealthStatus.Degraded, await AfterAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(4, log.Texts.Count);
        Assert.All(log.Texts, text => Assert.Contains("rpt.usp_DatasetViewState", text, StringComparison.Ordinal));

        // An answer clears it: the next build has its own time again.
        known = true;
        Assert.Equal(HealthStatus.Healthy, await AfterAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(4, log.Texts.Count);
        known = false;
        Assert.Equal(HealthStatus.Healthy, await AfterAsync(TimeSpan.FromSeconds(1)));

        // Nobody asked for a long time: the two moments are not one long wait.
        Assert.Equal(HealthStatus.Healthy, await AfterAsync(ReportDatasetsUnknownSince.Limit * 3));
    }

    /// <summary>F336: a rebuild that runs is no fault; one that did not finish is, and neither says that a data set must be published again.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("Rebuilding", HealthStatus.Healthy, "are being rebuilt")]
    [InlineData("RebuildFailed", HealthStatus.Degraded, "did not finish")]
    [InlineData("Stale", HealthStatus.Degraded, "publish again")]
    public async Task A_rebuild_of_the_report_views_is_named(string state, HealthStatus status, string said)
    {
        var views = Substitute.For<IReportDatasetViewGenerator>();
        views.ViewStatesAsync(Arg.Any<CancellationToken>()).Returns(
            [new DatasetViewState("ds_One", 1, 1, "Current"), new DatasetViewState("ds_Two", 1, 1, state)]);

        var result = await CheckAsync(views);

        Assert.Equal(status, result.Status);
        Assert.Contains(said, result.Description, StringComparison.Ordinal);
        Assert.Contains("rpt.ds_Two", result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("rpt.ds_One", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Many_calls_at_once_ask_the_database_once()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<DatasetViewState>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var views = Substitute.For<IReportDatasetViewGenerator>();
        views.ViewStatesAsync(Arg.Any<CancellationToken>()).Returns(_ => gate.Task);
        var check = Check(views, new ReportDatasetsUnknownSince(), new Warnings(), new HealthResultCache());

        var calls = Enumerable.Range(0, 20).Select(_ => check.CheckHealthAsync(Context, CancellationToken.None)).ToList();
        gate.SetResult([]);
        var results = await Task.WhenAll(calls);

        await views.Received(1).ViewStatesAsync(Arg.Any<CancellationToken>());
        Assert.All(results, r => Assert.Equal(HealthStatus.Healthy, r.Status));
    }

    /// <summary>The error SqlClient gives at its time limit; it has no public constructor.</summary>
    private async Task<SqlException> CommandTimeoutAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("WAITFOR DELAY '00:00:30'", connection) { CommandTimeout = 1 };
        var error = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal(-2, error.Number);
        return error;
    }

    private async Task<IReadOnlyList<DatasetViewState>> FailAsync()
    {
        await ExecuteAsync("THROW 50000, N'no such procedure', 1;");
        return [];
    }

    private static string Body(string code) => $"\n-- ECR report dataset {code}, revision 1.\nSELECT 1 AS a";

    private async Task AddDatasetAsync(string code)
    {
        await using var db = sql.CreateContext();
        var user = new User(code, code, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Guid.NewGuid().ToString("N")));
        var dataset = new ReportDataset(code, new LocalizedText(new Dictionary<string, string> { ["en"] = code }));
        db.AddRange(user, dataset);
        await db.SaveChangesAsync();

        var revision = new ReportDatasetRevision(dataset.Id, 1);
        revision.Publish(user.Id, "test", Now);
        db.Add(revision);
        await db.SaveChangesAsync();
        await ExecuteAsync($"CREATE VIEW rpt.ds_{code} AS {Body(code)}");
    }

    private async Task ExecuteAsync(string text)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync(text);
    }

    private async Task<HealthCheckResult> CheckAsync()
    {
        await using var db = sql.CreateContext();
        return await CheckAsync(new ReportDatasetViewGenerator(db));
    }

    private static Task<HealthCheckResult> CheckAsync(IReportDatasetViewGenerator views)
        => Check(views, new ReportDatasetsUnknownSince(), new Warnings()).CheckHealthAsync(Context, CancellationToken.None);

    private static ReportDatasetsHealthCheck Check(
        IReportDatasetViewGenerator views, ReportDatasetsUnknownSince unknownSince, Warnings log, HealthResultCache? cache = null)
        => new(views, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), log, unknownSince, cache);

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Warnings : ILogger<ReportDatasetsHealthCheck>
    {
        public List<string> Texts { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Texts.Add(formatter(state, exception));
            }
        }
    }
}
