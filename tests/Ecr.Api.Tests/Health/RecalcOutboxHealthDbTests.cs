using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// integ-recalc-self-heal: the administrator sees recalculations that could not be queued for a long time; a new one, one that failed a
/// few times and a queued one are not reported.
/// </summary>
[Collection("SqlServer")]
public sealed class RecalcOutboxHealthDbTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData(4, 5, true)]
    [InlineData(3, 5, false)]
    [InlineData(0, -16, true)]
    [InlineData(0, -14, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Intent_that_waits_too_long_is_reported_until_it_is_dispatched(int attempts, int availableInMinutes, bool reported)
    {
        // Far in the past, so the rows of other tests of this database are not due yet at the moment of the check.
        var now = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(Random.Shared.Next(1_000_000) * 60);
        var key = $"health{Guid.NewGuid():N}";
        await using var db = sql.CreateContext();
        try
        {
            var others = await WaitingAsync(now);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
                VALUES ('HealthTest', {key}, N'null', {now.AddMinutes(-90)}, {now.AddMinutes(availableInMinutes)}, {attempts})
                """);

            Assert.Equal(others + (reported ? 1 : 0), await WaitingAsync(now));

            await db.Database.ExecuteSqlAsync($"UPDATE itg.RecalcOutbox SET DispatchedAt = {now} WHERE DedupKey = {key}");
            Assert.Equal(others, await WaitingAsync(now));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox WHERE DedupKey = {key}");
        }
    }

    /// <summary>A large publish: old due parts wait in line while others are dispatched. A failing one is reported all the same.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Long_line_that_moves_is_healthy()
    {
        var now = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(Random.Shared.Next(1_000_000) * 60);
        var prefix = $"line{Guid.NewGuid():N}";
        await using var db = sql.CreateContext();
        async Task AddAsync(string key, int availableMinutesAgo, int attempts, DateTime? dispatchedAt)
            => await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, DispatchedAt)
                VALUES ('HealthTest', {prefix + key}, N'null', {now.AddMinutes(-90)}, {now.AddMinutes(-availableMinutesAgo)}, {attempts}, {dispatchedAt})
                """);
        try
        {
            await AddAsync("a", 40, 0, null);
            await AddAsync("b", 40, 0, null);
            await AddAsync("old", 40, 0, now.AddMinutes(-16));
            var stopped = await WaitingAsync(now);
            Assert.True(stopped >= 2);

            await AddAsync("recent", 40, 0, now.AddMinutes(-1));
            var failing = await WaitingAsync(now);
            Assert.True(failing <= stopped - 2);

            await AddAsync("failing", 40, RecalcOutboxHealthCheck.FailedAttempts, null);
            Assert.Equal(failing + 1, await WaitingAsync(now));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox WHERE DedupKey LIKE {prefix + "%"}");
        }
    }

    private async Task<int> WaitingAsync(DateTime now)
    {
        await using var db = sql.CreateContext();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now);
        var result = await new RecalcOutboxHealthCheck(db, clock, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>())
            .CheckHealthAsync(
                new HealthCheckContext
                {
                    Registration = new HealthCheckRegistration("recalcoutbox", Substitute.For<IHealthCheck>(), null, null),
                },
                CancellationToken.None);
        var count = result.Data.TryGetValue("waiting", out var waiting) ? (int)waiting : 0;
        Assert.Equal(count == 0 ? HealthStatus.Healthy : HealthStatus.Degraded, result.Status);
        return count;
    }
}
