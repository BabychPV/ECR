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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// F78: while the report views are built, their definitions are locked, and the check <c>reportdatasets</c> reads exactly these. It
/// waited until the end of the build, and <c>/health/ready</c> with it. Now it gives up after about 2 s and says that the state is not
/// known at the moment: neither an error nor yellow, because nothing is broken.
/// </summary>
[Collection("SqlServer")]
public sealed class ReportDatasetsHealthWaitTests(SqlServerFixture sql)
{
    /// <summary>Far below the 30 s a command waits by default, far above the limit of the check.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);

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
        => new ReportDatasetsHealthCheck(
                views, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), NullLogger<ReportDatasetsHealthCheck>.Instance)
            .CheckHealthAsync(
                new HealthCheckContext
                {
                    Registration = new HealthCheckRegistration("reportdatasets", Substitute.For<IHealthCheck>(), null, null),
                },
                CancellationToken.None);
}
