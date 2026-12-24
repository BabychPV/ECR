// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueTargetLockTests.cs
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The lock of a job target (<see cref="DbJobQueue.LockWaitingOfTargetSql"/>): one order for the targets of a batch, a refusal when it is
/// not granted, and its price.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DbJobQueueTargetLockTests(SqlServerFixture sql, ITestOutputHelper output) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Two transactions queue jobs for the same targets in opposite order while a third holds the one in the middle. 1200 targets are more
    /// than one statement takes.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(1200)]
    public async Task Two_batches_with_the_same_targets_in_opposite_order_do_not_deadlock(int count)
    {
        var (errors, jobs) = await OppositeAsync(count, (queue, requests) => queue.EnqueueManyAsync(requests, CancellationToken.None));

        Assert.Empty(errors);
        Assert.Equal(count, jobs);
    }

    /// <summary>The control: the same jobs one by one, each transaction in its own order, must deadlock at the same point.</summary>
    [Fact]
    public async Task Control_the_same_targets_one_by_one_in_opposite_order_deadlock()
    {
        var (errors, _) = await OppositeAsync(3, async (queue, requests) =>
        {
            foreach (var request in requests)
            {
                await queue.EnqueueAsync(request, CancellationToken.None);
            }
        });

        Assert.True(SqlStallClassifier.IsDeadlock(Assert.Single(errors)));
    }

    /// <summary>
    /// The request is the victim of a deadlock on the lock of its target: the server returns only a code. The request ends with an error
    /// that is treated like a deadlock, queues nothing and leaves no transaction behind.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Request_that_does_not_get_the_target_is_refused_and_queues_nothing(bool ofCaller)
    {
        var target = Target();
        await using var a = NewHost();
        await using var b = NewHost();
        await a.Db.Database.OpenConnectionAsync();
        await b.Db.Database.OpenConnectionAsync();
        var other = $"test.{Guid.NewGuid():N}";
        // A command of its own: with parameters the setting would end with the command.
        await b.Db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW;");
        await b.Db.Database.ExecuteSqlRawAsync(
            "EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Session';", other);

        Exception? refusal;
        int open;
        await using (var holder = await a.Db.Database.BeginTransactionAsync())
        {
            await HoldAsync(a, target);
            var tx = ofCaller ? await b.Db.Database.BeginTransactionAsync() : null;
            var session = await SessionAsync(b);
            var request = Task.Run(() => b.Queue.EnqueueAsync(Request(target), CancellationToken.None));
            await UntilWaitAsync([session]);
            var back = Task.Run(() => a.Db.Database.ExecuteSqlRawAsync(
                "EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction';", other));

            // The assertions come after everybody has let go: an open command would hide them.
            refusal = await Record.ExceptionAsync(() => request.WaitAsync(Soon));
            if (tx is not null)
            {
                await tx.RollbackAsync();
                await tx.DisposeAsync();
            }

            open = await NumberAsync(b.Db, "SELECT @@TRANCOUNT AS [Value]");
            await b.Db.Database.ExecuteSqlRawAsync("EXEC sp_releaseapplock @Resource = {0}, @LockOwner = 'Session';", other);
            await back.WaitAsync(Soon);
            await holder.RollbackAsync();
        }

        Assert.Equal(SqlStallClassifier.JobTargetNotLockedNumber, Assert.IsType<SqlException>(refusal).Number);
        Assert.Equal(0, open);
        await using var db = Sql.CreateContext();
        Assert.Equal(0, await db.JobProgresses.CountAsync(p => p.TargetKey == target));
    }

    /// <summary>Prints what the locks add to a batch of 1, 100 and 1000 documents; asserts only that all jobs are there.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(1000)]
    public async Task Price_of_the_locks_of_a_batch(int count)
    {
        await using var warm = NewHost();
        await warm.Queue.EnqueueManyAsync([Request(Target())], CancellationToken.None);
        foreach (var ofCaller in new[] { false, true })
        {
            var batches = new List<double>();
            var locks = new List<double>();
            for (var round = 0; round < 5; round++)
            {
                await using var host = NewHost();
                await host.Db.Database.OpenConnectionAsync();
                var requests = Enumerable.Range(0, count).Select(_ => Request(Target())).ToList();
                await using (var tx = ofCaller ? await host.Db.Database.BeginTransactionAsync() : null)
                {
                    var watch = Stopwatch.StartNew();
                    var results = await host.Queue.EnqueueManyAsync(requests, CancellationToken.None);
                    batches.Add(watch.Elapsed.TotalMilliseconds);
                    Assert.Equal(count, results.Count(r => r.Outcome == JobEnqueueOutcome.Created));
                    if (tx is not null)
                    {
                        await tx.CommitAsync();
                    }
                }

                await using var alone = await host.Db.Database.BeginTransactionAsync();
                var only = Stopwatch.StartNew();
                await host.Db.Database.ExecuteSqlRawAsync("""
                    DECLARE @i int = 0, @name nvarchar(255);
                    WHILE @i < {0}
                    BEGIN
                        SET @name = CONCAT(N'price.', {1}, N'.', @i);
                        EXEC sys.sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;
                        SET @i += 1;
                    END;
                    """, ofCaller ? count * 2 : count, Guid.NewGuid().ToString("N"));
                locks.Add(only.Elapsed.TotalMilliseconds);
                await alone.RollbackAsync();
            }

            output.WriteLine(FormattableString.Invariant(
                $"{count} jobs, transaction of the caller {ofCaller}: batch {Median(batches):F1} ms, its locks alone {Median(locks):F1} ms"));
        }
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);

    /// <summary>Returns the errors of the two transactions and the number of waiting jobs afterwards.</summary>
    private async Task<(List<SqlException> Errors, int Jobs)> OppositeAsync(
        int count, Func<DbJobQueue, IReadOnlyList<JobEnqueueRequest>, Task> enqueue)
    {
        var prefix = Target();
        var targets = Enumerable.Range(0, count).Select(i => FormattableString.Invariant($"{prefix}-{i:D5}")).ToList();
        await using var holder = NewHost();
        await using var a = NewHost();
        await using var b = NewHost();
        await a.Db.Database.OpenConnectionAsync();
        await b.Db.Database.OpenConnectionAsync();
        int[] sessions = [await SessionAsync(a), await SessionAsync(b)];
        Task<SqlException?> first;
        Task<SqlException?> second;
        await using (var tx = await holder.Db.Database.BeginTransactionAsync())
        {
            await HoldAsync(holder, targets[count / 2]);
            first = Task.Run(() => InTransactionAsync(a, [.. targets.Select(t => Request(t))], enqueue));
            second = Task.Run(() => InTransactionAsync(b, [.. targets.AsEnumerable().Reverse().Select(t => Request(t))], enqueue));
            await UntilWaitAsync(sessions);
            await tx.RollbackAsync();
        }

        var errors = new[] { await first.WaitAsync(Soon), await second.WaitAsync(Soon) }.OfType<SqlException>().ToList();
        await using var db = Sql.CreateContext();
        return (errors, await db.JobProgresses.CountAsync(p => p.TargetKey!.StartsWith(prefix) && p.State == "Queued"));
    }

    private static async Task<SqlException?> InTransactionAsync(
        Host host, IReadOnlyList<JobEnqueueRequest> requests, Func<DbJobQueue, IReadOnlyList<JobEnqueueRequest>, Task> enqueue)
    {
        await using var tx = await host.Db.Database.BeginTransactionAsync();
        try
        {
            await enqueue(host.Queue, requests);
            await tx.CommitAsync();
            return null;
        }
        catch (SqlException ex)
        {
            return ex;
        }
    }

    private static Task<int> HoldAsync(Host host, string target)
        => host.Db.Database.ExecuteSqlRawAsync("DECLARE @target nvarchar(200) = {0};\n" + DbJobQueue.LockWaitingOfTargetSql, target);

    private static Task<int> SessionAsync(Host host) => NumberAsync(host.Db, "SELECT CONVERT(int, @@SPID) AS [Value]");

    private static async Task<int> NumberAsync(EcrDbContext db, string text) => (await db.Database.SqlQueryRaw<int>(text).ToListAsync())[0];

    private async Task UntilWaitAsync(int[] sessions)
    {
        await using var look = Sql.CreateContext();
        var waits = 0;
        for (var i = 0; i < 200 && waits < sessions.Length; i++)
        {
            await Task.Delay(50);
            waits = (await look.Database.SqlQueryRaw<int>(
                "SELECT CONVERT(int, session_id) AS [Value] FROM sys.dm_exec_requests WHERE blocking_session_id <> 0").ToListAsync())
                .Count(sessions.Contains);
        }

        Assert.True(waits == sessions.Length, "not everybody waits: the test would show nothing");
    }
}
