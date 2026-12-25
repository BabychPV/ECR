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
    // Outside 1..720 hours the nearest allowed value holds: the page answers, and the card still warns.
    [InlineData("Succeeded", 721, "2000000000", true)]
    [InlineData("Succeeded", 719, "2000000000", false)]
    [InlineData("Succeeded", 2, "-5", true)]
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
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:ConsistencyCheck:OverdueAfterHours"] = threshold,
                // The limit of the cleanup card is another one: raising it does not silence this card.
                ["Calculations:SupersededPurge:NotDeletingAfterHours"] = "700",
                ["Calculations:SupersededPurge:NightWindow"] = "23:10-04:20",
            })
            .Build();
        var card = await new ConsistencyCheckHealthCheck(
                db, new TestClock(Now), Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), configuration)
            {
                Zone = TimeZoneInfo.CreateCustomTimeZone("test+3", TimeSpan.FromHours(3), "test+3", "test+3"),
            }
            .CheckHealthAsync(
                new HealthCheckContext { Registration = new HealthCheckRegistration("consistency", Substitute.For<IHealthCheck>(), null, null) },
                CancellationToken.None);

        Assert.Equal(overdue ? HealthStatus.Degraded : HealthStatus.Healthy, card.Status);
        Assert.Equal(overdue, card.Data.ContainsKey("since"));
        // A card that is fine says when the check last ran: without the date "on schedule" cannot be checked by a person.
        if (!overdue && status is "Succeeded" or "Degraded")
        {
            var ran = Now.AddHours(-hoursAgo);
            Assert.Contains($"{ran:yyyy-MM-dd HH:mm} UTC ({ran.AddHours(3):yyyy-MM-dd HH:mm} server time)", card.Description, StringComparison.Ordinal);
        }

        if (!overdue && status is null)
        {
            Assert.Contains("No check has finished yet", card.Description, StringComparison.Ordinal);
        }

        if (overdue && status == "Succeeded")
        {
            var since = Now.AddHours(-hoursAgo);
            Assert.Contains($"{since:yyyy-MM-dd HH:mm} UTC ({since.AddHours(3):yyyy-MM-dd HH:mm} server time)", card.Description, StringComparison.Ordinal);
            Assert.Contains("between 23:10 and 04:20 server time", card.Description, StringComparison.Ordinal);
        }
    }
}
