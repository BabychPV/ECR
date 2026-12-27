// tests/Ecr.Api.Tests/Security/DocumentValidateBudgetMemoryTests.cs
using System.Globalization;
using System.Security.Claims;
using Ecr.Api.Auth;
using Ecr.Api.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>I20: a server that runs for days keeps the counters of the users of the last minutes, and forgets nobody who is being limited.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait("Requirement", "I20")]
public sealed class DocumentValidateBudgetMemoryTests
{
    private const int Permit = 3;
    private readonly ManualClock _clock = new();

    [Fact]
    public void Twenty_cycles_of_users_keep_the_users_of_one_cycle()
    {
        const int users = 500;
        var budget = Budget();
        for (var cycle = 0; cycle < 20; cycle++)
        {
            for (var user = 0; user < users; user++)
            {
                Assert.True(budget.TryCharge(Of((cycle * users) + user), 1));
            }

            Assert.True(budget.Count <= users, $"{budget.Count} users are kept after {cycle + 1} cycles of {users}");
            _clock.Advance(TimeSpan.FromMinutes(2));
        }
    }

    /// <summary>ASP.NET Core keeps a partition of its own for each user and drops it only when the limiter says how long it is idle.</summary>
    [Fact]
    public void The_limiter_of_a_user_says_that_it_is_idle_after_its_minute()
    {
        var limiter = Budget().LimiterFor("user:1");
        using (limiter.AttemptAcquire())
        {
            Assert.Null(limiter.IdleDuration);
        }

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(limiter.IdleDuration >= TimeSpan.FromMinutes(1), $"{limiter.IdleDuration}");
    }

    /// <summary>Others come and the old ones are forgotten; the user who is at the limit stays at it until his own minute has passed.</summary>
    [Fact]
    public void A_user_at_the_limit_is_not_forgotten_before_his_minute_is_over()
    {
        var budget = Budget();
        Assert.True(budget.TryCharge(Of(2), 1));
        _clock.Advance(TimeSpan.FromSeconds(40));
        Assert.True(budget.TryCharge(Of(1), Permit));
        _clock.Advance(TimeSpan.FromSeconds(40));
        for (var user = 10; user < 1_000; user++)
        {
            Assert.True(budget.TryCharge(Of(user), 1));
        }

        Assert.False(budget.TryCharge(Of(1), 1));
        using (var refused = budget.LimiterFor(DocumentValidateBudget.PartitionKeyOf(Of(1))).AttemptAcquire())
        {
            Assert.False(refused.IsAcquired);
            Assert.True(refused.TryGetMetadata(System.Threading.RateLimiting.MetadataName.RetryAfter, out var after));
            Assert.InRange(after, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        }

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(budget.TryCharge(Of(1), 1));
    }

    private DocumentValidateBudget Budget()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DocumentValidateRateLimitPolicy.PermitKey] = Permit.ToString(CultureInfo.InvariantCulture),
            })
            .Build();
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration).AddSingleton<TimeProvider>(_clock).BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<DocumentValidateBudget>(services);
    }

    private static DefaultHttpContext Of(int userId)
        => new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(AuthenticationSetup.UserIdClaim, userId.ToString(CultureInfo.InvariantCulture))], "test")),
        };

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
