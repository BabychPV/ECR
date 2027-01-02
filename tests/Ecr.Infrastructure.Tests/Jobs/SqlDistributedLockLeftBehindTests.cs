// tests/Ecr.Infrastructure.Tests/Jobs/SqlDistributedLockLeftBehindTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F440: a closed connection goes back to the pool with its session, and the session keeps its application locks until somebody takes that
/// connection again. A job that was stopped just as the server gave it the lock of a document left the document locked for minutes.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F440")]
public sealed class SqlDistributedLockLeftBehindTests(SqlServerFixture sql)
{
    private readonly string _resource = $"test-{Guid.NewGuid():N}";

    [Fact]
    public async Task A_caller_stopped_after_the_server_gave_the_lock_leaves_it_free()
    {
        using var stop = new CancellationTokenSource();
        // It waits: the question whether the lock is free takes the lock for a moment.
        var taking = SqlDistributedLock.AcquireAsync(
            Pool("holder"), _resource, TimeSpan.FromSeconds(10), Side("WAITFOR DELAY '00:00:20';"), stop.Token);
        await UntilAsync(async () => !await IsFreeAsync());

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taking);
        Assert.True(await IsFreeAsync(), "The lock stayed with a connection of the pool.");
    }

    [Fact]
    public async Task A_command_that_fails_with_the_lock_taken_leaves_it_free()
    {
        await Assert.ThrowsAsync<SqlException>(() => SqlDistributedLock.AcquireAsync(
            Pool("holder"), _resource, TimeSpan.Zero, Side("SELECT 1 / 0;", read: true), CancellationToken.None));

        Assert.True(await IsFreeAsync(), "The lock stayed with a connection of the pool.");
    }

    [Theory]
    [InlineData("THROW 50000, N'injected', 1;")]
    [InlineData("BEGIN TRANSACTION; THROW 50000, N'injected', 1;")]
    public async Task A_command_that_fails_before_the_release_leaves_the_lock_free(string batch)
    {
        var held = await SqlDistributedLock.TryAcquireAsync(Pool("holder"), _resource, CancellationToken.None);
        Assert.NotNull(held);
        held.BeforeRelease(Side(batch));

        await held.DisposeAsync();

        Assert.True(await IsFreeAsync(), "The lock stayed with a connection of the pool.");
    }

    private static SqlLockSideBatch Side(string batch, bool read = false)
        => new(batch, () => [], read ? async (reader, ct) => await reader.ReadAsync(ct) : null);

    /// <summary>A pool of its own: the same pool would hand out the connection with the lock, and taking it again frees the lock.</summary>
    private string Pool(string name)
        => new SqlConnectionStringBuilder(sql.ConnectionString) { ApplicationName = $"{name}-{_resource}", ConnectRetryCount = 0 }.ConnectionString;

    private async Task<bool> IsFreeAsync()
    {
        await using var other = await SqlDistributedLock.TryAcquireAsync(Pool("other"), _resource, CancellationToken.None);
        return other is not null;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Set-up: the lock was not taken.");
            await Task.Delay(50);
        }
    }
}
