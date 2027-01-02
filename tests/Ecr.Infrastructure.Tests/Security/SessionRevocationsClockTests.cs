// tests/Ecr.Infrastructure.Tests/Security/SessionRevocationsClockTests.cs
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>F427: the row of a revoked session lives by the clock that counts the session, not by that of the database server.</summary>
[Collection("SqlServer")]
public sealed class SessionRevocationsClockTests(SqlServerFixture sql)
{
    /// <summary>
    /// The server is two hours ahead. A session valid for one more hour is revoked, then another one is, which clears what has expired: the
    /// first stays revoked. Mutation: take the time of the server in the deletion - the first session works again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_revoked_session_stays_revoked_while_its_cookie_is_valid()
    {
        var now = DateTime.UtcNow.AddHours(-2);
        var first = Guid.NewGuid();

        await using var db = sql.CreateContext();
        await Revocations(db, now).RevokeAsync(first, 1, now.AddHours(1), "idle-client", CancellationToken.None);
        await Revocations(db, now).RevokeAsync(Guid.NewGuid(), 1, now.AddHours(1), "idle-client", CancellationToken.None);

        Assert.True(await Revocations(db, now).IsRevokedAsync(first, CancellationToken.None));
    }

    /// <summary>A server of its own each time: nothing is remembered.</summary>
    private static SessionRevocations Revocations(Ecr.Infrastructure.Persistence.EcrDbContext db, DateTime now)
        => new(db, new MemoryCache(new MemoryCacheOptions()), new ConfigurationBuilder().Build(), new TestClock(now));
}
