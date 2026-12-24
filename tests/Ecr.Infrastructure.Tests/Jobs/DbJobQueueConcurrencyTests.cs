// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueConcurrencyTests.cs
using System.Collections.Concurrent;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Гонки черги між хостами (<c>D14-01</c>, правки А і В «Аудиту»): claim з
/// READPAST, коалесценція постановок, «1 Running + 1 Queued позаду» на ціль.
/// </summary>
/// <remarks>Мутаційні докази — в описі коміту.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DbJobQueueConcurrencyTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan NotBlocked = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Незакомічений_claim_хоста_A_не_блокує_B_і_B_бере_іншу_задачу()
    {
        await EnqueueAsync();
        await EnqueueAsync();
        await using var a = NewHost();
        await using var b = NewHost();

        await using var tx = await a.Db.Database.BeginTransactionAsync();
        var taken = await a.ClaimAsync("host/a");

        Task<ClaimedJob?>? other = null;
        try
        {
            other = b.ClaimAsync("host/b");
            var second = await other.WaitAsync(NotBlocked);

            Assert.NotNull(second);
            Assert.NotEqual(taken!.Claim.JobId, second.Claim.JobId);
        }
        finally
        {
            await tx.RollbackAsync();
            if (other is not null)
            {
                await other.ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    [Fact]
    [Trait("Requirement", "ФВ-12.3")]
    public async Task Два_хости_по_чотири_воркери_беруть_кожну_з_50_задач_рівно_раз()
    {
        for (var i = 0; i < 50; i++)
        {
            await EnqueueAsync();
        }

        var claims = new ConcurrentBag<JobClaimToken>();
        using var start = new SemaphoreSlim(0);

        var workers = Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            await using var host = NewHost();
            await start.WaitAsync();
            // Стеля — щоб зламаний claim, що бере те саме по колу, не завис тест.
            while (claims.Count < 200 && await host.ClaimAsync($"host/{w % 2}/{w}") is { } job)
            {
                claims.Add(job.Claim);
            }
        })).ToArray();

        start.Release(8);
        await Task.WhenAll(workers);

        Assert.Equal(50, claims.Count);
        Assert.Equal(50, claims.Select(c => c.JobId).Distinct(StringComparer.Ordinal).Count());

        // Кожна видана оренда — та, що в базі: подвійний claim лишив би один токен «мертвим».
        await using var db = Sql.CreateContext();
        var tokens = await db.JobProgresses.AsNoTracking().Where(p => p.Lane != null)
            .ToDictionaryAsync(p => p.JobId, p => p.ClaimToken);
        Assert.All(claims, c => Assert.Equal(c.Token, tokens[c.JobId]));
    }

    [Fact]
    public async Task Пятдесят_паралельних_постановок_на_одну_ціль_дають_одну_Queued()
    {
        var hosts = Enumerable.Range(0, 50).Select(_ => NewHost()).ToArray();
        try
        {
            // З'єднання відкриті заздалегідь: інакше відкриття пулу розтягує
            // старт і постановки йдуть майже послідовно — гонки немає. Раундів
            // кілька: вікно гонки вузьке, один раунд ловить її не щоразу.
            await Task.WhenAll(hosts.Select(h => h.Db.Database.OpenConnectionAsync()));

            for (var round = 0; round < 10; round++)
            {
                var target = Target();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var enqueues = hosts.Select(async h =>
                {
                    await start.Task;
                    return await h.Queue.EnqueueAsync(Request(target), CancellationToken.None);
                }).ToArray();

                start.SetResult();
                var results = await Task.WhenAll(enqueues);

                Assert.Single(results.Select(r => r.JobId).Distinct(StringComparer.Ordinal));
                Assert.Single(results, r => r.Outcome == JobEnqueueOutcome.Created);

                await using var db = Sql.CreateContext();
                Assert.Equal(1, await db.JobProgresses.CountAsync(p => p.TargetKey == target && p.State == "Queued"));
            }
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Running_і_20_постановок_дають_одну_Queued_позаду_яку_claim_не_бере_доки_Running()
    {
        var target = Target();
        var runningId = await EnqueueAsync(target);
        await using var host = NewHost();
        var running = await host.ClaimAsync();

        var behind = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => EnqueueAsync(target))));
        var behindId = Assert.Single(behind.Distinct(StringComparer.Ordinal));
        Assert.NotEqual(runningId, behindId);

        // Сторонню задачу ставимо ПІСЛЯ: у порядку AvailableAt вона позаду Queued на ціль.
        var unrelated = await EnqueueAsync();

        Assert.Equal(unrelated, (await host.ClaimAsync())?.Claim.JobId);
        Assert.Null(await host.ClaimAsync());

        Assert.True(await host.Queue.CompleteAsync(running!.Claim, CancellationToken.None));
        Assert.Equal(behindId, (await host.ClaimAsync())?.Claim.JobId);
    }

    [Fact]
    public async Task Незакомічене_завершення_Running_не_блокує_claim_і_Queued_позаду_не_стає_другою_Running()
    {
        // Правка А: NOT EXISTS іде БЕЗ READPAST. Running, що в цю мить виходить
        // зі стану під чужою транзакцією, читається останньою закоміченою
        // версією (ще Running) — Queued позаду не береться, а claim не чекає.
        var target = Target();
        await EnqueueAsync(target);
        await using var a = NewHost();
        await using var b = NewHost();
        var running = (await a.ClaimAsync("host/a"))!.Claim;
        var behind = await EnqueueAsync(target);
        var unrelated = await EnqueueAsync();

        await using (var tx = await a.Db.Database.BeginTransactionAsync())
        {
            Assert.True(await a.Queue.CompleteAsync(running, CancellationToken.None));

            Task<ClaimedJob?>? pending = null;
            try
            {
                pending = b.ClaimAsync("host/b");
                Assert.Equal(unrelated, (await pending.WaitAsync(NotBlocked))?.Claim.JobId);
            }
            finally
            {
                await tx.RollbackAsync();
                if (pending is not null)
                {
                    await pending.ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }
        }

        // Відкат: Running лишилась — Queued позаду й далі не береться.
        Assert.Null(await b.ClaimAsync("host/b"));

        await using var db = Sql.CreateContext();
        Assert.Equal(1, await db.JobProgresses.CountAsync(p => p.TargetKey == target && p.State == "Running"));
        Assert.Equal("Queued", (await RowAsync(behind))!.State);
    }

    /// <summary>
    /// The claim takes the row and then its entry in the index of targets. A new request for the same target that comes between the two waits
    /// for the row and holds nothing the claim still needs; otherwise one of them is the victim of a deadlock.
    /// </summary>
    [Fact]
    public async Task Request_that_meets_a_claim_half_way_waits_without_holding_the_target()
    {
        var target = Target();
        var claimed = await EnqueueAsync(target);
        await using var a = NewHost();
        await using var b = NewHost();
        Task<JobEnqueueResult> request;
        await using (var tx = await a.Db.Database.BeginTransactionAsync())
        {
            await a.Db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET [Percent] = 1 WHERE JobId = {claimed}");
            request = Task.Run(() => b.Queue.EnqueueAsync(Request(target), CancellationToken.None));
            await using (var look = Sql.CreateContext())
            {
                var waits = 0;
                for (var i = 0; i < 100 && waits == 0; i++)
                {
                    await Task.Delay(50);
                    waits = (await look.Database.SqlQuery<int>($"""
                        SET NOCOUNT ON;
                        DECLARE @own TABLE (sql_handle varbinary(64));
                        INSERT @own SELECT w.sql_handle FROM sys.dm_exec_requests AS w
                         WHERE w.database_id = DB_ID() AND w.blocking_session_id <> 0 AND w.sql_handle IS NOT NULL;
                        SELECT COUNT(*) AS [Value] FROM @own AS o CROSS APPLY sys.dm_exec_sql_text(o.sql_handle) AS t
                         WHERE t.text LIKE N'%ecr:jobqueue-enqueue%'
                        """).ToListAsync())[0];
                }

                Assert.True(waits > 0, "the request does not wait: the test would show nothing");
            }

            await a.Db.Database.ExecuteSqlAsync(
                $"SET LOCK_TIMEOUT 1000; UPDATE itg.JobProgress SET [State] = 'Running' WHERE JobId = {claimed}; SET LOCK_TIMEOUT -1;");
            await tx.CommitAsync();
        }

        var answer = await request.WaitAsync(NotBlocked);
        Assert.Equal(JobEnqueueOutcome.Created, answer.Outcome);
        Assert.NotEqual(claimed, answer.JobId);
    }

    /// <summary>A request in a long transaction holds the waiting job, but not one that runs already: its heartbeat must go on.</summary>
    [Theory]
    [InlineData("Queued", true)]
    [InlineData("Running", false)]
    public async Task Only_a_waiting_job_is_held_by_a_request_for_it(string state, bool held)
    {
        var job = await EnqueueAsync(Target());
        await ExecAsync($"UPDATE itg.JobProgress SET [State] = N'{state}' WHERE JobId = @id;", job);
        await using var a = NewHost();
        await using var tx = await a.Db.Database.BeginTransactionAsync();
        await a.Db.Database.ExecuteSqlRawAsync("DECLARE @first nvarchar(100) = {0};\n" + DbJobQueue.LockFirstSql, job);

        var beat = await Record.ExceptionAsync(
            () => ExecAsync("SET LOCK_TIMEOUT 500; UPDATE itg.JobProgress SET HeartbeatAt = SYSUTCDATETIME() WHERE JobId = @id;", job));

        Assert.Equal(held ? 1222 : 0, (beat as Microsoft.Data.SqlClient.SqlException)?.Number ?? (beat is null ? 0 : -1));
    }

    /// <summary>
    /// A running job goes back to the queue, or on to its next step, while another job waits for the same target. Whoever holds that waiting
    /// job at this moment (a new request, a cancel, a request that also stops the running job) goes on after it, and nobody is a victim.
    /// </summary>
    [Theory]
    [InlineData("retry", "request")]
    [InlineData("retry", "cancel")]
    [InlineData("retry", "superseding request")]
    [InlineData("next step", "request")]
    [InlineData("next step", "cancel")]
    [InlineData("next step", "superseding request")]
    public async Task Owner_that_gives_its_job_back_waits_for_the_holder_of_the_waiting_one(string owner, string holder)
    {
        var (running, behind, errors) = await MeetHalfWayAsync(owner, holder);

        Assert.Empty(errors);
        var cancelled = holder == "cancel";
        Assert.Equal(cancelled ? "Queued" : "Cancelled", (await RowAsync(running))!.State);
        Assert.Equal(cancelled ? "Cancelled" : "Queued", (await RowAsync(behind))!.State);
    }

    /// <summary>
    /// The control of the test above: an owner that locks its own row, then the target, then the waiting row meets the same holders at the
    /// same point and must end in a deadlock. If it does not, the test above proves nothing.
    /// </summary>
    [Theory]
    [InlineData("request")]
    [InlineData("cancel")]
    [InlineData("superseding request")]
    public async Task Control_owner_that_locks_the_target_before_the_waiting_row_deadlocks(string holder)
    {
        var (_, _, errors) = await MeetHalfWayAsync("wrong order", holder);

        Assert.Equal([DeadlockVictim], errors);
    }

    private const int DeadlockVictim = 1205;

    /// <summary>
    /// Session A holds the waiting job as <paramref name="holder"/> does half way; session B, the owner of the running one, starts and must
    /// wait for A; then A does the rest. Returns the error numbers of both.
    /// </summary>
    private async Task<(string Running, string Behind, List<int> Errors)> MeetHalfWayAsync(string owner, string holder)
    {
        var target = Target();
        var running = await EnqueueAsync(target);
        await using var a = NewHost();
        await using var b = NewHost();
        var claim = (await b.ClaimAsync())!.Claim;
        Assert.Equal(running, claim.JobId);
        var behind = await EnqueueAsync(target);
        await a.Db.Database.OpenConnectionAsync();
        await b.Db.Database.OpenConnectionAsync();
        var (sessionA, sessionB) = (await SessionAsync(a), await SessionAsync(b));

        var errors = new List<int>();
        Task<bool> back;
        await using (var tx = await a.Db.Database.BeginTransactionAsync())
        {
            _ = holder switch
            {
                "request" => await a.Db.Database.ExecuteSqlRawAsync(
                    "DECLARE @target nvarchar(200) = {0};\n" + DbJobQueue.LockWaitingOfTargetSql, target),
                "cancel" => await a.Db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET [Percent] = 1 WHERE JobId = {behind}"),
                _ => (await a.Queue.EnqueueAsync(Request(target), CancellationToken.None)).JobId == behind ? 1 : 0,
            };

            back = Task.Run(() => owner switch
            {
                "retry" => b.Queue.RequeueAsync(claim, TimeSpan.Zero, CancellationToken.None),
                "next step" => b.Queue.ContinueAsync(claim, "{}", TimeSpan.Zero, 202601, CancellationToken.None),
                _ => LockInWrongOrderAsync(b, running),
            });
            await UntilWaitsAsync(sessionB, sessionA);

            try
            {
                if (holder == "cancel")
                {
                    Assert.Equal(CancelOutcome.Cancelled, await a.Queue.RequestCancelAsync(behind, CancellationToken.None));
                }
                else
                {
                    var request = Request(target) with { SupersedeRunning = holder == "superseding request" };
                    Assert.Equal(behind, (await a.Queue.EnqueueAsync(request, CancellationToken.None)).JobId);
                }

                await tx.CommitAsync();
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                errors.Add(ex.Number);
            }
        }

        try
        {
            Assert.True(await back.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            errors.Add(ex.Number);
        }

        return (running, behind, errors);
    }

    /// <summary>
    /// A running job ends, or goes back to the queue, while a request that supersedes it comes in and nothing waits for the target yet: the
    /// request waits for the row of the running job and holds nothing its owner still needs.
    /// </summary>
    [Theory]
    [InlineData("complete", "Succeeded", JobEnqueueOutcome.Created)]
    [InlineData("retry", "Queued", JobEnqueueOutcome.CoalescedIntoQueued)]
    [InlineData("next step", "Queued", JobEnqueueOutcome.CoalescedIntoQueued)]
    public async Task Request_that_supersedes_a_job_waits_for_its_owner_and_holds_nothing_it_needs(
        string owner, string state, JobEnqueueOutcome outcome)
    {
        var (running, answer, errors) = await SupersedeHalfWayAsync(owner, wrongOrder: false);

        Assert.Empty(errors);
        Assert.Equal(state, (await RowAsync(running))!.State);
        Assert.Equal(outcome, answer!.Outcome);
        Assert.Equal("Queued", (await RowAsync(answer.JobId))!.State);
    }

    /// <summary>The control: a request that locks the entries of the target before the running row must end in a deadlock at the same point.</summary>
    [Theory]
    [InlineData("complete")]
    [InlineData("retry")]
    [InlineData("next step")]
    public async Task Control_request_that_locks_the_target_before_the_superseded_row_deadlocks(string owner)
    {
        var (_, _, errors) = await SupersedeHalfWayAsync(owner, wrongOrder: true);

        Assert.Equal([DeadlockVictim], errors);
    }

    /// <summary>
    /// The owner holds what it takes first (the row of its running job, and before it the target if it gives the job back), the request starts
    /// and must wait for it, then the
    /// owner does the rest. Returns the error numbers of both.
    /// </summary>
    private async Task<(string Running, JobEnqueueResult? Answer, List<int> Errors)> SupersedeHalfWayAsync(string owner, bool wrongOrder)
    {
        var target = Target();
        var running = await EnqueueAsync(target);
        await using var a = NewHost();
        await using var b = NewHost();
        var claim = (await b.ClaimAsync())!.Claim;
        Assert.Equal(running, claim.JobId);
        await a.Db.Database.OpenConnectionAsync();
        await b.Db.Database.OpenConnectionAsync();
        var (sessionA, sessionB) = (await SessionAsync(a), await SessionAsync(b));

        var errors = new List<int>();
        Task<JobEnqueueResult?> request;
        await using (var tx = await b.Db.Database.BeginTransactionAsync())
        {
            if (owner != "complete")
            {
                await b.Db.Database.ExecuteSqlRawAsync(
                    "DECLARE @id nvarchar(100) = {0}, @token uniqueidentifier = {1}, @target nvarchar(200);\n" + DbJobQueue.LockWaitingBehindOwnerSql,
                    claim.JobId, claim.Token);
            }

            Assert.True(await b.Queue.FenceAsync(claim, CancellationToken.None));
            request = Task.Run(() => SupersedeAsync(a, target, running, wrongOrder));
            await UntilWaitsAsync(sessionA, sessionB);

            try
            {
                Assert.True(await (owner switch
                {
                    "complete" => b.Queue.CompleteAsync(claim, CancellationToken.None),
                    "retry" => b.Queue.RequeueAsync(claim, TimeSpan.Zero, CancellationToken.None),
                    _ => b.Queue.ContinueAsync(claim, "{}", TimeSpan.Zero, 202601, CancellationToken.None),
                }));
                await tx.CommitAsync();
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                errors.Add(ex.Number);
            }
        }

        JobEnqueueResult? answer = null;
        try
        {
            answer = await request.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            errors.Add(ex.Number);
        }

        return (running, answer, errors);
    }

    /// <summary>In a transaction of its own: without one the queue repeats a request that was the victim, and the test would not see it.</summary>
    private static async Task<JobEnqueueResult?> SupersedeAsync(Host host, string target, string running, bool wrongOrder)
    {
        await using var tx = await host.Db.Database.BeginTransactionAsync();
        JobEnqueueResult? answer = null;
        if (wrongOrder)
        {
            await host.Db.Database.ExecuteSqlAsync($"""
                DECLARE @found nvarchar(200);
                SELECT @found = TargetKey
                FROM itg.JobProgress WITH (UPDLOCK, HOLDLOCK, INDEX(UX_JobProgress_Target_Queued))
                WHERE TargetKey = {target} AND TargetKey IS NOT NULL AND [State] = 'Queued';
                SELECT @found = TargetKey
                FROM itg.JobProgress WITH (UPDLOCK, INDEX(UX_JobProgress_Target_Running))
                WHERE TargetKey = {target} AND TargetKey IS NOT NULL AND [State] = 'Running';
                UPDATE itg.JobProgress SET CancelRequestedAt = SYSUTCDATETIME() WHERE JobId = {running};
                """);
        }
        else
        {
            answer = await host.Queue.EnqueueAsync(Request(target) with { SupersedeRunning = true }, CancellationToken.None);
        }

        await tx.CommitAsync();
        return answer;
    }

    private async Task UntilWaitsAsync(int waiting, int holding)
    {
        await using var look = Sql.CreateContext();
        var waits = 0;
        for (var i = 0; i < 100 && waits == 0; i++)
        {
            await Task.Delay(50);
            waits = (await look.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests
                 WHERE session_id = {waiting} AND blocking_session_id = {holding}
                """).ToListAsync())[0];
        }

        Assert.True(waits > 0, "one session does not wait for the other: the test would show nothing");
    }

    private static async Task<int> SessionAsync(Host host)
        => (await host.Db.Database.SqlQuery<int>($"SELECT CONVERT(int, @@SPID) AS [Value]").ToListAsync())[0];

    private static async Task<bool> LockInWrongOrderAsync(Host host, string running)
    {
        await host.Db.Database.ExecuteSqlAsync($"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @target nvarchar(200), @behind nvarchar(100);
            SELECT @target = TargetKey FROM itg.JobProgress WITH (UPDLOCK) WHERE JobId = {running};
            SELECT @behind = JobId
            FROM itg.JobProgress WITH (UPDLOCK, HOLDLOCK, INDEX(UX_JobProgress_Target_Queued))
            WHERE TargetKey = @target AND TargetKey IS NOT NULL AND [State] = 'Queued';
            UPDATE itg.JobProgress SET [Percent] = 1 WHERE JobId = @behind;
            COMMIT TRANSACTION;
            """);
        return true;
    }

    [Theory]
    [InlineData("/* ecr:jobqueue-claim */", "Index Seek [IX_JobProgress_Claim]")]
    [InlineData("/* ecr:jobqueue-reclaim */", "Index Seek [IX_JobProgress_Claim]")]
    [InlineData("/* ecr:jobqueue-enqueue */", "Index Seek [UX_JobProgress_Target_Queued]")]
    public async Task Запити_черги_з_параметрами_шукають_по_фільтрованому_індексу(string marker, string expected)
    {
        // Правка В: фільтровані індекси й параметри (@lane, @target) — без
        // OPTION(RECOMPILE). План беремо з кешу за маркером у тексті запиту: той
        // самий, яким щойно виконались постановка і claim (переклейм пробується
        // першим, тож виконуються обидва).
        await EnqueueAsync(Target());
        await using var host = NewHost();
        Assert.NotNull(await host.ClaimAsync());

        // ⛔ Лише через PlanCache: прямий APPLY над усім кешем відкриває чужі бази (Msg 924, Z8-01).
        var raw = await PlanCache.LatestPlanAsync(Sql.ConnectionString, marker);
        Assert.False(raw is null, $"плану з маркером {marker} немає в кеші: запит не кешується");

        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var access = XDocument.Parse(raw).Descendants(ns + "RelOp")
            .SelectMany(op => op.Elements(ns + "IndexScan")
                .Where(s => (string?)s.Attribute("Lookup") is not ("1" or "true"))
                .SelectMany(s => s.Elements(ns + "Object"))
                .Where(o => (string?)o.Attribute("Alias") == "[q]")
                .Select(o => $"{(string?)op.Attribute("PhysicalOp")} {(string?)o.Attribute("Index")}"))
            .ToList();

        Assert.Equal(new List<string> { expected }, access);
    }
}
