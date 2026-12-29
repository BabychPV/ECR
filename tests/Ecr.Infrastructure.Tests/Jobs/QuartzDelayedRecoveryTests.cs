// tests/Ecr.Infrastructure.Tests/Jobs/QuartzDelayedRecoveryTests.cs
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.Matchers;
using Quartz.Spi;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-582: відкладена постановка Quartz (автоперерахунок після правки, ланки джерел), що чекала вікна злиття, переживає
/// перезапуск процесу — новий процес на тій самій базі ставить її знову РІВНО раз зі злитим тілом; виконана, злита чи знята
/// постановка не повторюється.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): (1) <c>QuartzDelayedJobRecovery.RecoverAsync</c> одразу <c>return 0</c> — червоний «перезапуск»;
/// (2) у <c>QuartzJobScheduler.EnqueueCoreAsync</c> прибрати <c>delayed.SaveAsync</c> — червоний «перезапуск»; (3) у
/// <c>CoalesceAsync</c> прибрати <c>PersistMergeAsync</c> після злиття — червоний «перезапуск» (тіло першої постановки);
/// (4) у <c>OrphansAsync</c> прибрати перше <c>DELETE</c> (виконані) — червоний «виконана не повторюється».
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "D-582")]
public sealed class QuartzDelayedRecoveryTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(30);

    private static readonly int[] MonthsA = [3];

    private static readonly int[] MonthsB = [5];

    private static readonly int[] SheetsA = [1, 2];

    private static readonly int[] SheetsB = [2, 3];

    private readonly List<IScheduler> schedulers = [];

    /// <summary>Таблицю пишуть лише ці тести (колекція <c>SqlServer</c> — послідовно): чистий старт кожного.</summary>
    public async Task InitializeAsync()
    {
        await using var db = Context();
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var scheduler in schedulers)
        {
            await scheduler.Shutdown(waitForJobsToComplete: false);
        }
    }

    [Fact]
    public async Task Перезапуск_у_вікні_злиття_відновлює_задачу_один_раз_зі_злитим_тілом()
    {
        var document = Random.Shared.NextInt64(1_000_000_000, 9_000_000_000);
        var target = CalculationTrigger.AutoTargetOf(document, new PeriodKey(202610));

        // Процес 1: дві правки в межах вікна — одна задача, що чекає; годинник процесу на дві години позаду, тож строк уже минув.
        var factory1 = Factory();
        var quartz1 = await factory1.GetScheduler();
        schedulers.Add(quartz1);
        var clock1 = new FixedClock(DateTime.UtcNow.AddHours(-2));
        string first;
        await using (var db = Context())
        {
            var jobs1 = new QuartzJobScheduler(
                factory1, new JobProgressStore(db), clock1, delayed: new QuartzDelayedJobStore(db));
            first = await jobs1.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                target,
                new { DocumentId = document, PeriodKey = 202610, SourceMonths = MonthsA, SourceHop = 2, SkipIfFresh = true, ApproverSheets = SheetsA },
                CalculationTrigger.EditDebounce,
                CancellationToken.None);
            Assert.Equal(first, await jobs1.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                target,
                new { DocumentId = document, PeriodKey = 202610, SourceMonths = MonthsB, SourceHop = 1, ApproverSheets = SheetsB },
                CalculationTrigger.EditDebounce,
                CancellationToken.None));
        }

        // Процес 1 зник, не стартувавши задачі; прибирання на старті процесу 2 закрило його рядок-дзеркало (Failed, без спроби).
        await quartz1.Shutdown(waitForJobsToComplete: false);
        await SweepAsync(first);

        // Процес 2 на тій самій базі.
        var (jobs2, job) = await StartedAsync();
        await using (var db = Context())
        {
            Assert.Equal(1, await QuartzDelayedJobRecovery.RecoverAsync(
                new QuartzDelayedJobStore(db), jobs2(db), new SystemClock(), null, CancellationToken.None));
        }

        var payload = JsonDocument.Parse(await job.First.Task.WaitAsync(Safety)).RootElement;
        Assert.Equal(document, payload.GetProperty("documentId").GetInt64());
        Assert.Equal("3,5", string.Join(',', payload.GetProperty("sourceMonths").EnumerateArray().Select(e => e.GetInt32())));
        Assert.Equal(1, payload.GetProperty("sourceHop").GetInt32());
        Assert.Equal("2", string.Join(',', payload.GetProperty("approverSheets").EnumerateArray().Select(e => e.GetInt32())));
        Assert.False(payload.TryGetProperty("skipIfFresh", out var skip) && skip.GetBoolean());

        // Другий старт (чи сусідній інстанс) нічого не повторює.
        await using (var db = Context())
        {
            Assert.Equal(0, await QuartzDelayedJobRecovery.RecoverAsync(
                new QuartzDelayedJobStore(db), jobs2(db), new SystemClock(), null, CancellationToken.None));
            Assert.False(await db.PendingDelayedJobs.AnyAsync(p => p.JobId == first));
        }

        // No fixed pause: a repeat would come only from a second RecoverAsync scheduling it (it returned 0), and a job placed twice
        // would be seen here.
        await NothingLeftToRunAsync();
        Assert.Equal(1, job.Runs);
    }

    [Fact]
    public async Task Виконана_знята_чи_жива_постановка_не_повторюється()
    {
        var (jobs, job) = await StartedAsync();
        var clock = new SystemClock();

        // (а) Виконана в цьому процесі: слід знято на старті задачі.
        var document = Random.Shared.NextInt64(1_000_000_000, 9_000_000_000);
        string done;
        await using (var db = Context())
        {
            done = await jobs(db).EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                CalculationTrigger.AutoTargetOf(document, new PeriodKey(202610)),
                new { DocumentId = document, PeriodKey = 202610 },
                TimeSpan.FromHours(1),
                CancellationToken.None);
            Assert.True(await db.PendingDelayedJobs.AnyAsync(p => p.JobId == done));
        }

        // The due time is far away, so the trace cannot vanish by itself on a slow runner; the test makes the job due at the moment it
        // chooses. Its own trigger is moved (not a second one added), so afterwards nothing is left waiting.
        var quartz = schedulers[^1];
        var trigger = Assert.Single(await quartz.GetTriggersOfJob(new JobKey(done)));
        Assert.NotNull(await quartz.RescheduleJob(trigger.Key, TriggerBuilder.Create().ForJob(done).StartNow().Build()));

        await job.First.Task.WaitAsync(Safety);
        await using (var db = Context())
        {
            Assert.False(await db.PendingDelayedJobs.AnyAsync(p => p.JobId == done));
        }

        // (б) Знята з черги (скасування на ціль): слід знято.
        var cancelledDocument = Random.Shared.NextInt64(1_000_000_000, 9_000_000_000);
        var cancelledTarget = CalculationTrigger.AutoTargetOf(cancelledDocument, new PeriodKey(202610));
        string cancelled;
        await using (var db = Context())
        {
            cancelled = await jobs(db).EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                cancelledTarget, new { DocumentId = cancelledDocument, PeriodKey = 202610 }, TimeSpan.FromHours(1), CancellationToken.None);
            Assert.True(await jobs(db).CancelQueuedAsync<IRecalculationJob>(cancelledTarget, null, CancellationToken.None));
            Assert.False(await db.PendingDelayedJobs.AnyAsync(p => p.JobId == cancelled));
        }

        // (в) Слід, що лишився від задачі, яка вже стартувала й завершилась (збій видалення), — видаляється без повтору;
        // (г) слід живої задачі іншого інстанса (дзеркало Queued) — не чіпається.
        var stale = $"{nameof(IRecalculationJob)}~doc{document}-p202611-auto~{Guid.NewGuid():N}";
        var alive = $"{nameof(IRecalculationJob)}~doc{document}-p202612-auto~{Guid.NewGuid():N}";
        await using (var db = Context())
        {
            var progress = new JobProgressStore(db);
            var store = new QuartzDelayedJobStore(db);
            foreach (var id in new[] { stale, alive })
            {
                await progress.QueueAsync(id, typeof(IRecalculationJob).FullName!, clock.UtcNow, CancellationToken.None);
                await store.SaveAsync(
                    id, typeof(IRecalculationJob).FullName!, $"{{\"documentId\":{document}}}", clock.UtcNow.AddHours(-1), null,
                    clock.UtcNow, CancellationToken.None);
            }

            await db.JobProgresses.Where(p => p.JobId == stale)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, "Succeeded").SetProperty(p => p.Attempt, 1));

            Assert.Equal(0, await QuartzDelayedJobRecovery.RecoverAsync(store, jobs(db), clock, null, CancellationToken.None));
            Assert.False(await db.PendingDelayedJobs.AnyAsync(p => p.JobId == stale));
            Assert.True(await db.PendingDelayedJobs.AnyAsync(p => p.JobId == alive));
            await store.DeleteAsync(alive, CancellationToken.None);
        }

        // No fixed pause: a repeat would come only from a second RecoverAsync scheduling it (it returned 0), and a job placed twice
        // would be seen here.
        await NothingLeftToRunAsync();
        Assert.Equal(1, job.Runs);
    }

    /// <summary>
    /// F347: whatever fails, every row is in the table before, during and after each attempt, and the first pass that can queue them does. The database
    /// that is gone ends a pass (the others would only wait for it too); a failure of one job does not keep the others back.
    /// </summary>
    /// <param name="away">The database is gone; otherwise the queue refuses.</param>
    /// <remarks>Mutation: delete the row before its job is queued - red.</remarks>
    [Theory]
    [Trait("Finding", "F347")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_row_is_lost_when_every_attempt_to_queue_fails(bool away)
    {
        var ids = await StoredRowsAsync(3, DateTime.UtcNow);
        var during = new List<int>();
        var quartz = Substitute.For<IBackgroundJobScheduler>();
        quartz.EnqueueCoalescedDelayedAsync<IRecalculationJob>(default!, default, default, default, default).ReturnsForAnyArgs(_ => RefuseAsync());

        for (var pass = 1; pass <= 6; pass++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => RecoverAsync(_ => quartz));
            Assert.Equal(3, await StoredAsync(ids));
            Assert.Equal(pass * (away ? 1 : 3), during.Count);
        }

        Assert.All(during, stored => Assert.Equal(3, stored));

        var (jobs, job) = await StartedAsync();
        Assert.Equal(3, await RecoverAsync(jobs));
        Assert.Equal(0, await StoredAsync(ids));
        await NothingLeftToRunAsync();
        Assert.Equal(3, job.Runs);

        async Task<string> RefuseAsync()
        {
            during.Add(await StoredAsync(ids));
            throw away ? new TimeoutException("the database does not answer") : new InvalidOperationException("refused");
        }
    }

    /// <summary>
    /// F347: an overdue job is queued again, and the process ends before its scheduler starts (a later step of the start throws). The next process runs it.
    /// </summary>
    /// <remarks>Mutation: queue an overdue job without a delay - it has no row, and nothing knows it any more: red.</remarks>
    [Fact]
    [Trait("Finding", "F347")]
    public async Task An_overdue_job_outlives_a_start_that_fails_after_it_was_queued()
    {
        var old = await StoredRowsAsync(1, DateTime.UtcNow.AddHours(-2));
        var (failed, waiting) = await NotStartedAsync();
        Assert.Equal(1, await RecoverAsync(waiting));

        var again = Assert.Single(await failed.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Name;
        Assert.Equal(0, await StoredAsync(old));
        Assert.Equal(1, await StoredAsync([again]));

        await failed.Shutdown(waitForJobsToComplete: false);
        await SweepAsync(again);

        var (jobs, job) = await StartedAsync();
        Assert.Equal(1, await RecoverAsync(jobs));
        await NothingLeftToRunAsync();
        Assert.Equal(1, job.Runs);
        await using var db = Context();
        Assert.False(await db.PendingDelayedJobs.AnyAsync());
    }

    /// <summary>
    /// F347: the database does not answer, or its answer is lost, when the new row is written or the old one deleted. The next pass leaves one job in the
    /// queue, not two, and the old row is gone.
    /// </summary>
    /// <param name="statement">The statement that fails once.</param>
    /// <param name="done">It was done, only the answer is lost.</param>
    [Theory]
    [Trait("Finding", "F347")]
    [InlineData("INSERT INTO itg.PendingDelayedJob", false)]
    [InlineData("INSERT INTO itg.PendingDelayedJob", true)]
    [InlineData("DELETE FROM itg.PendingDelayedJob", false)]
    [InlineData("DELETE FROM itg.PendingDelayedJob", true)]
    public async Task A_statement_that_fails_once_leaves_one_job(string statement, bool done)
    {
        var ids = await StoredRowsAsync(1, DateTime.UtcNow.AddHours(1));
        var (quartz, jobs) = await NotStartedAsync();
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                         .UseSqlServer(sql.ConnectionString).AddInterceptors(new FailsOnce(statement, done)).Options))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => QuartzDelayedJobRecovery.RecoverAsync(
                new QuartzDelayedJobStore(db), jobs(db), new SystemClock(), null, CancellationToken.None));
        }

        var deleted = done && statement.StartsWith("DELETE", StringComparison.Ordinal);
        Assert.Equal(deleted ? 0 : 1, await StoredAsync(ids));

        Assert.Equal(deleted ? 0 : 1, await RecoverAsync(jobs));
        Assert.Equal(0, await StoredAsync(ids));
        var job = Assert.Single(await quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Name;
        Assert.Equal(1, await StoredAsync([job]));
    }

    /// <summary>F347: the row joins a job that has no row of its own. That job is gone with the process, so the row stays.</summary>
    /// <remarks>Mutation: delete the row whatever its job became - red.</remarks>
    [Fact]
    [Trait("Finding", "F347")]
    public async Task A_row_that_joined_a_job_without_one_stays()
    {
        var ids = await StoredRowsAsync(1, DateTime.UtcNow.AddHours(-1));
        var (quartz, jobs) = await NotStartedAsync();
        await using (var db = Context())
        {
            await jobs(db).EnqueueCoalescedAsync<IRecalculationJob>(QuartzDelayedJobRecovery.TargetOf(ids[0])!, new { }, CancellationToken.None);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoverAsync(jobs));

        Assert.Single(await quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup()));
        Assert.Equal(1, await StoredAsync(ids));
    }

    /// <summary>
    /// F347: the first two of three rows cannot be written into the queue. The third is, and nothing says of the other two that they wait: a pass later
    /// they do, each once.
    /// </summary>
    /// <remarks>Mutation: no <c>store.Forget()</c> - the save of the third row writes the two that failed too, as jobs that wait for ever: red.</remarks>
    [Fact]
    [Trait("Finding", "F347")]
    public async Task A_row_that_fails_is_not_written_with_the_next_one()
    {
        var ids = await StoredRowsAsync(3, DateTime.UtcNow.AddHours(1));
        var (quartz, jobs) = await NotStartedAsync();
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                         .UseSqlServer(sql.ConnectionString).AddInterceptors(new RefusesNewJobs(times: 2)).Options))
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => QuartzDelayedJobRecovery.RecoverAsync(
                new QuartzDelayedJobStore(db), jobs(db), new SystemClock(), null, CancellationToken.None));
        }

        Assert.Equal(await QueuedAsync(), await SaidToWaitAsync());
        Assert.Single(await QueuedAsync());
        Assert.Equal(2, await StoredAsync(ids));

        Assert.Equal(2, await RecoverAsync(jobs));
        Assert.Equal(await QueuedAsync(), await SaidToWaitAsync());
        Assert.Equal(3, (await QueuedAsync()).Count);
        Assert.Equal(0, await StoredAsync(ids));

        async Task<List<string>> QueuedAsync()
            => [.. (await quartz.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Select(k => k.Name).Order(StringComparer.Ordinal)];

        async Task<List<string>> SaidToWaitAsync()
        {
            var targets = ids.Select(i => i[..(i.LastIndexOf('~') + 1)]).ToList();
            await using var db = Context();
            var waiting = await db.JobProgresses.Where(p => p.State == "Queued").Select(p => p.JobId).ToListAsync();
            return [.. waiting.Where(w => targets.Any(t => w.StartsWith(t, StringComparison.Ordinal))).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>F347: a job of a newer version, or a key this version cannot read: the row belongs to a server that can.</summary>
    /// <param name="jobCode">Type of the job; <c>null</c> - a known one.</param>
    /// <param name="key">Beginning of the key.</param>
    [Theory]
    [Trait("Finding", "F347")]
    [InlineData("Ecr.Application.Ports.IJobOfANewerVersion", "IJobOfANewerVersion~target~")]
    [InlineData(null, "no-target-")]
    public async Task A_row_this_version_does_not_know_stays(string? jobCode, string key)
    {
        var id = key + Guid.NewGuid().ToString("N");
        await using (var db = Context())
        {
            await new QuartzDelayedJobStore(db).SaveAsync(
                id, jobCode ?? typeof(IRecalculationJob).FullName!, "{}", DateTime.UtcNow.AddHours(-1), null, DateTime.UtcNow, CancellationToken.None);
        }

        var quartz = Substitute.For<IBackgroundJobScheduler>();
        Assert.Equal(0, await RecoverAsync(_ => quartz));

        Assert.Empty(quartz.ReceivedCalls());
        Assert.Equal(1, await StoredAsync([id]));
    }

    /// <summary>F347: two servers start together and see the same rows. Each row becomes one job, in one of them; the one that comes second tries again.</summary>
    /// <remarks>Mutation: no lock - both read the rows before either has deleted one: red.</remarks>
    [Fact]
    [Trait("Finding", "F347")]
    public async Task Two_servers_queue_a_row_once()
    {
        var ids = await StoredRowsAsync(5, DateTime.UtcNow.AddHours(1));
        var (first, firstJobs) = await NotStartedAsync();
        var (second, secondJobs) = await NotStartedAsync();

        var recovered = await Task.WhenAll(InTurnAsync(firstJobs), InTurnAsync(secondJobs)).WaitAsync(Safety);

        Assert.Equal(5, recovered.Sum());
        Assert.Equal(0, await StoredAsync(ids));
        Assert.Equal(
            5,
            (await first.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Count + (await second.GetJobKeys(GroupMatcher<JobKey>.AnyGroup())).Count);

        async Task<int> InTurnAsync(Func<EcrDbContext, IBackgroundJobScheduler> jobs)
        {
            while (true)
            {
                try
                {
                    return await RecoverAsync(jobs);
                }
                catch (TimeoutException)
                {
                    await Task.Delay(20);
                }
            }
        }
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private async Task<int> RecoverAsync(Func<EcrDbContext, IBackgroundJobScheduler> scheduler)
    {
        await using var db = Context();
        return await QuartzDelayedJobRecovery.RecoverAsync(
            new QuartzDelayedJobStore(db), scheduler(db), new SystemClock(), null, CancellationToken.None);
    }

    /// <summary>Rows of a process that is gone: no job of theirs is alive.</summary>
    private async Task<List<string>> StoredRowsAsync(int count, DateTime dueAt)
    {
        var ids = new List<string>();
        await using var db = Context();
        for (var i = 0; i < count; i++)
        {
            ids.Add($"{nameof(IRecalculationJob)}~doc{Random.Shared.NextInt64(1_000_000_000, 9_000_000_000)}-p202610-auto~{Guid.NewGuid():N}");
            await new QuartzDelayedJobStore(db)
                .SaveAsync(ids[i], typeof(IRecalculationJob).FullName!, "{}", dueAt, null, DateTime.UtcNow, CancellationToken.None);
        }

        return ids;
    }

    private async Task<int> StoredAsync(List<string> ids)
    {
        await using var db = Context();
        return await db.PendingDelayedJobs.CountAsync(p => ids.Contains(p.JobId));
    }

    /// <summary>The queue of a process whose start is not over: jobs wait in it, and none runs.</summary>
    private async Task<(IScheduler Quartz, Func<EcrDbContext, QuartzJobScheduler> Jobs)> NotStartedAsync()
    {
        var factory = Factory();
        var quartz = await factory.GetScheduler();
        schedulers.Add(quartz);
        return (quartz, db => new QuartzJobScheduler(factory, new JobProgressStore(db), new SystemClock(), delayed: new QuartzDelayedJobStore(db)));
    }

    /// <summary>The first commands that write a new job are refused; the database itself answers.</summary>
    private sealed class RefusesNewJobs(int times) : DbCommandInterceptor
    {
        private int left = times;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Refuse(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Refuse(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Refuse(DbCommand command)
        {
            if (left > 0 && command.CommandText.Contains("INSERT INTO [itg].[JobProgress]", StringComparison.Ordinal))
            {
                left--;
                throw new InvalidOperationException("refused");
            }
        }
    }

    /// <summary>One statement fails once: before it is done, or after, when only its answer is lost.</summary>
    private sealed class FailsOnce(string statement, bool done) : DbCommandInterceptor
    {
        private bool failed;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Fail(command, now: !done);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Fail(command, now: done);
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void Fail(DbCommand command, bool now)
        {
            if (now && !failed && command.CommandText.StartsWith(statement, StringComparison.Ordinal))
            {
                failed = true;
                throw new TimeoutException("the database does not answer");
            }
        }
    }

    /// <summary>
    /// Every job of the running scheduler has run: no trigger waits and nothing executes. A job placed a second time would run
    /// before this returns (or wait until the time is up), so no pause is needed to see that there was none.
    /// </summary>
    private async Task NothingLeftToRunAsync()
    {
        var quartz = schedulers[^1];
        for (var until = DateTime.UtcNow + Safety; ; await Task.Delay(20))
        {
            var waiting = await quartz.GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup());
            if (waiting.Count == 0 && (await quartz.GetCurrentlyExecutingJobs()).Count == 0)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < until, "Still waiting to run: " + string.Join(", ", waiting));
        }
    }

    /// <summary>Те, що лишає прибирання на старті для черги процесу, що зник: <c>Failed</c>, спроби не було.</summary>
    private async Task SweepAsync(string jobId)
    {
        await using var db = Context();
        Assert.Equal(1, await db.JobProgresses.Where(p => p.JobId == jobId && p.State == "Queued" && p.Attempt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, "Failed")));
    }

    /// <summary>Запущений планувальник «процесу 2» з адаптером, що резолвить слід відкладених постановок.</summary>
    private async Task<(Func<EcrDbContext, QuartzJobScheduler> Jobs, RecordingRecalculationJob Job)> StartedAsync()
    {
        var job = new RecordingRecalculationJob();
        var services = new ServiceCollection();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IRecalculationJob>(job);
        services.AddScoped(_ => Context());
        services.AddScoped<QuartzDelayedJobStore>();
        var provider = services.BuildServiceProvider();

        var factory = Factory();
        var quartz = await factory.GetScheduler();
        schedulers.Add(quartz);
        quartz.JobFactory = new AdapterFactory(provider);
        await quartz.Start();

        return (db => new QuartzJobScheduler(factory, new JobProgressStore(db), new SystemClock(), delayed: new QuartzDelayedJobStore(db)), job);
    }

    private static StdSchedulerFactory Factory()
        => new(new NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-d582-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "2",
        });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }

    private sealed class AdapterFactory(IServiceProvider provider) : IJobFactory
    {
        public IJob NewJob(TriggerFiredBundle bundle, IScheduler scheduler)
            => new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance);

        public void ReturnJob(IJob job)
        {
        }
    }

    private sealed class RecordingRecalculationJob : IRecalculationJob
    {
        private int runs;

        public int Runs => Volatile.Read(ref runs);

        public ConcurrentQueue<string> Payloads { get; } = new();

        public TaskCompletionSource<string> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            var body = payload?.ToString() ?? string.Empty;
            Payloads.Enqueue(body);
            First.TrySetResult(body);
            return Task.CompletedTask;
        }
    }
}
