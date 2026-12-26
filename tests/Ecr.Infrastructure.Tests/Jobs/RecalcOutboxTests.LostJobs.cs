using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-memory-queue-lost-on-restart: what is stored again for the jobs of a process that has ended.</summary>
public sealed partial class RecalcOutboxTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Intents_closed_since_the_lost_job_was_queued_wait_again_once()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        await outbox.DoneByCallerAsync(await StoreAsync(db, outbox, [], "before"), CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));
        var job = await JobAsync<IRegistryImpactRecalculationJob>(db, clock.UtcNow, "src-t1", null);
        await outbox.DoneByCallerAsync(await StoreAsync(db, outbox, [], "a", "b"), CancellationToken.None);
        await outbox.DoneByCallerAsync(await StoreAsync(db, outbox, [], "a"), CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));

        await Lost(db, outbox, clock).StoreAsync(Only(db, job), ending: false, CancellationToken.None);
        await Lost(db, outbox, clock).StoreAsync(Only(db, job), ending: false, CancellationToken.None);

        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND DedupKey = 'a'"));
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND DedupKey = 'b'"));
        Assert.Equal(0, await CountAsync("DispatchedAt IS NULL AND DedupKey = 'before'"));
        Assert.Equal(2, await outbox.DispatchOnceAsync(CancellationToken.None));
    }

    /// <summary>A job another job has queued has no intent: its document is recalculated, the month it names or every month.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Lost_job_without_an_intent_has_its_document_recalculated()
    {
        const int March = 209503;
        const int April = 209504;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var named = await builder.BuildAsync(March);
        await builder.AddPeriodAsync(named, new PeriodKey(April));
        var whole = await builder.BuildAsync(March);
        await builder.AddPeriodAsync(whole, new PeriodKey(April));

        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        string[] jobs =
        [
            await JobAsync<IRecalculationJob>(db, clock.UtcNow, $"doc{named.DocumentId}-p{April}-dependents", named.DocumentId),
            await JobAsync<IFormulaRecalculationJob>(db, clock.UtcNow, $"doc{whole.DocumentId}-formula-u5", whole.DocumentId),
        ];

        await Lost(db, outbox, clock).StoreAsync(Only(db, jobs), ending: false, CancellationToken.None);

        var stored = await db.RecalcOutbox.AsNoTracking().Where(o => o.DispatchedAt == null).ToListAsync();
        var ofNamed = Assert.Single(stored, o => o.PayloadJson.Contains($"\"documentId\":{named.DocumentId},", StringComparison.Ordinal));
        Assert.DoesNotContain($"{March}", ofNamed.PayloadJson, StringComparison.Ordinal);
        Assert.Contains($"{April}", ofNamed.PayloadJson, StringComparison.Ordinal);
        var ofWhole = Assert.Single(stored, o => o.PayloadJson.Contains($"\"documentId\":{whole.DocumentId},", StringComparison.Ordinal));
        Assert.Contains($"{March}", ofWhole.PayloadJson, StringComparison.Ordinal);
        Assert.Contains($"{April}", ofWhole.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>A process that is ending does not take the work itself: the job it would queue would be lost as well.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Process_that_ends_leaves_the_work_to_the_next_one()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        var job = await JobAsync<IRegistryImpactRecalculationJob>(db, clock.UtcNow, "src-t1", null);
        await outbox.DoneByCallerAsync(await StoreAsync(db, outbox, [], "a"), CancellationToken.None);

        await Lost(db, outbox, clock).StoreAsync(Only(db, job), ending: true, CancellationToken.None);

        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
        Assert.Equal(0, await outbox.DispatchOnceAsync(CancellationToken.None));
        clock.Advance(RecalcOutbox.CallerGrace);
        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
    }

    /// <summary>
    /// F99: the attempt that queued the job did not fail, a person stopped the service. Counted as failed, it made the submission say
    /// "could not be started (failed attempts: 1)". Attempts that did fail before stay counted, and so does a process that broke off.
    /// </summary>
    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(true, 2, 2)]
    [InlineData(false, 0, 1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Stopping_the_service_is_no_failed_attempt(bool stopped, int failedBefore, int counted)
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        var job = await JobAsync<IRegistryImpactRecalculationJob>(db, clock.UtcNow, "src-t1", null);
        await StoreAsync(db, outbox, [], "a");
        await db.RecalcOutbox.ExecuteUpdateAsync(set => set.SetProperty(o => o.Attempts, failedBefore));
        clock.Advance(RecalcOutbox.CallerGrace);
        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));

        await Lost(db, outbox, clock).StoreAsync(Only(db, job), ending: stopped, CancellationToken.None);

        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
        Assert.Equal(1, await CountAsync($"DispatchedAt IS NULL AND Attempts = {counted}"));
    }

    /// <summary>
    /// A recalculation that ends its process each time is tried less and less often: between two attempts the service is up, and a person
    /// can sign in.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Recalculation_lost_again_and_again_waits_longer_each_time()
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: false, new CountingHandler());
        var job = await JobAsync<IRegistryImpactRecalculationJob>(db, clock.UtcNow, "src-t1", null);
        await StoreAsync(db, outbox, [], "a");
        clock.Advance(RecalcOutbox.CallerGrace);
        var log = Substitute.For<ILogger<LostRecalculations>>();
        log.IsEnabled(LogLevel.Error).Returns(true);

        for (var attempt = 1; attempt <= RecalcOutbox.AlertAttempts; attempt++)
        {
            Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
            await new LostRecalculations(db, outbox, Substitute.For<IBackgroundJobScheduler>(), clock, log)
                .StoreAsync(Only(db, job), ending: false, CancellationToken.None);

            clock.Advance(RecalcOutbox.BackoffAfter(attempt) - TimeSpan.FromSeconds(1));
            Assert.True(await outbox.DispatchOnceAsync(CancellationToken.None) == 0, $"Queued again too early after attempt {attempt}.");
            Assert.Equal(1, await CountAsync("DispatchedAt IS NULL"));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(attempt == RecalcOutbox.AlertAttempts ? 1 : 0, log.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(ILogger.Log)));
        }

        // Lost too often: the service stays up, and the health check shows the calculation as failed.
        Assert.Equal(1, await CountAsync("DispatchedAt IS NULL AND Attempts = 10 AND LastError = N'The process ended before the recalculation did.'"));
        clock.Advance(LostRecalculations.LostTooOftenWait - RecalcOutbox.BackoffAfter(RecalcOutbox.AlertAttempts) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await outbox.DispatchOnceAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));

        // Lost once more: a person removes the cause and restarts the service, and does not wait another day.
        await Lost(db, outbox, clock).StoreAsync(Only(db, job), ending: false, CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(1));
        await Lost(db, outbox, clock).StoreAsync(Only(db), ending: true, CancellationToken.None);
        clock.Advance(RecalcOutbox.CallerGrace);
        Assert.Equal(1, await outbox.DispatchOnceAsync(CancellationToken.None));
    }

    /// <summary>What another way keeps already is not stored twice.</summary>
    /// <param name="database">The queue is in the database; <c>false</c> - the job was delayed and has not started.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task Job_that_outlives_its_process_is_not_stored(bool database)
    {
        await ClearAsync();
        var clock = new TestClock(Start);
        await using var db = Context();
        var outbox = Outbox(db, clock, enlist: database, new CountingHandler());
        var job = await JobAsync<IRecalculationJob>(db, clock.UtcNow, "doc1-p209503-auto", null);
        if (!database)
        {
            await new QuartzDelayedJobStore(db).SaveAsync(
                job, typeof(IRecalculationJob).FullName!, "{}", clock.UtcNow, null, clock.UtcNow, CancellationToken.None);
        }

        await outbox.DoneByCallerAsync(await StoreAsync(db, outbox, [], "a"), CancellationToken.None);
        try
        {
            await Lost(db, outbox, clock, database).StoreAsync(Only(db, job), ending: false, CancellationToken.None);
            Assert.Equal(0, await CountAsync("DispatchedAt IS NULL"));
        }
        finally
        {
            await db.PendingDelayedJobs.Where(p => p.JobId == job).ExecuteDeleteAsync();
        }
    }

    [Theory]
    [InlineData("IRecalculationJob~doc5-p209503-auto~0", 209503)]
    [InlineData("IRecalculationJob~doc5-y2095-dependents~0", null)]
    [InlineData("IFormulaRecalculationJob~doc5-formula-u7~0", null)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public void Month_of_a_lost_job_comes_from_its_target(string jobId, int? month) => Assert.Equal(month, LostRecalculations.MonthOf(jobId));

    private static LostRecalculations Lost(EcrDbContext db, RecalcOutbox outbox, TestClock clock, bool database = false)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(database);
        return new LostRecalculations(db, outbox, jobs, clock);
    }

    private static IQueryable<JobProgress> Only(EcrDbContext db, params string[] jobs) => db.JobProgresses.Where(j => jobs.Contains(j.JobId));

    /// <summary>The row of a waiting job, as the queue in memory writes it.</summary>
    private static async Task<string> JobAsync<TJob>(EcrDbContext db, DateTime at, string target, long? documentId)
    {
        var row = new JobProgress($"{typeof(TJob).Name}~{target}~{Guid.NewGuid():N}", typeof(TJob).FullName!, at);
        row.Queue(at, documentId: documentId);
        db.JobProgresses.Add(row);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return row.JobId;
    }
}
