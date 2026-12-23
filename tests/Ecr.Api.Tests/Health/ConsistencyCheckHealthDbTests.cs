using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// The consistency check starts by itself only at night: a service that is down every night never runs it, and the card says so.
/// Works in a transaction that is rolled back: the maintenance journal is shared by the collection.
/// </summary>
[Collection("SqlServer")]
public sealed class ConsistencyCheckHealthDbTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>Hours since a run of the check with this status; the other job is always 100 hours old.</summary>
    [Theory]
    [InlineData("Succeeded", 47, null, false)]
    [InlineData("Degraded", 47, null, false)]
    [InlineData("Succeeded", 49, null, true)]
    [InlineData("Succeeded", 49, "72", false)]
    // A failed run or one still going is not a finished check.
    [InlineData("Failed", 1, null, true)]
    [InlineData("Running", 1, null, true)]
    // Never checked: measured from the oldest record of the journal.
    [InlineData(null, 0, null, true)]
    [InlineData(null, 0, "120", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Card_is_yellow_when_no_check_finished_for_too_long(string? status, int hoursAgo, string? threshold, bool overdue)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync(
            $"DELETE itg.MaintenanceRun; INSERT itg.MaintenanceRun (JobCode, StartedAt, FinishedAt, Status) VALUES (N'notification', {Now.AddHours(-100)}, {Now.AddHours(-100)}, N'Succeeded');");
        if (status is not null)
        {
            DateTime? finished = status == "Running" ? null : Now.AddHours(-hoursAgo);
            await db.Database.ExecuteSqlAsync(
                $"INSERT itg.MaintenanceRun (JobCode, StartedAt, FinishedAt, Status) VALUES (N'consistency-check', {Now.AddHours(-hoursAgo)}, {finished}, {status});");
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Calculations:SupersededPurge:NotDeletingAfterHours"] = threshold })
            .Build();
        var card = await new ConsistencyCheckHealthCheck(
                db, new TestClock(Now), Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), configuration)
            .CheckHealthAsync(
                new HealthCheckContext { Registration = new HealthCheckRegistration("consistency", Substitute.For<IHealthCheck>(), null, null) },
                CancellationToken.None);

        Assert.Equal(overdue ? HealthStatus.Degraded : HealthStatus.Healthy, card.Status);
        Assert.Equal(overdue, card.Data.ContainsKey("since"));
    }
}
