// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationBatchOrderTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Recalculation of a project: a document that reads another document of the same batch starts after it. Before, the documents went
/// by their id, a short consumer was finished long before its source, and the source's cascade calculated its months a second time.
/// </summary>
/// <remarks>Real queue, graph, cascade and jobs; the numbers themselves are not calculated. Periods 2099xx.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RecalculationBatchOrderTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly int[] Months = [11, 12];

    private static readonly DateTime Now = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The source has the HIGHER id, takes longer than its consumers and changes both months: no month of the batch is calculated twice.
    /// </summary>
    [Fact]
    public async Task No_month_is_calculated_twice_because_of_a_source_of_the_same_batch()
    {
        var world = new SourceDependencyWorld(Sql);
        var (link, code) = world.Link();
        var first = await world.DocumentAsync(Months, code);
        var second = await world.DocumentAsync(Months, code);
        var source = await world.DocumentAsync(Months);
        await world.BindingAsync(source.TemplateId, link);
        Assert.True(source.DocumentId > second.DocumentId);

        await FanOutAsync(source.ProjectId);

        // Free workers take whatever may start while the source is still being calculated.
        var (host, held) = await ClaimAsync();
        while (held is not null && held.DocumentId != source.DocumentId)
        {
            await RunAsync(host, held);
            (host, held) = await ClaimAsync();
        }

        Assert.NotNull(held);
        await DrainAsync();

        // The source ends; its change goes the way of the cascade.
        await RunAsync(host, held, changed: source.DocumentId);
        await RunSourceChangeJobsAsync();
        await DrainAsync();
        await ExecAsync(
            "UPDATE itg.JobProgress SET AvailableAt = SYSUTCDATETIME() WHERE [State] = 'Queued' AND AvailableAt < '9999-01-01' AND JobId <> @id;", "-");
        await DrainAsync();

        Assert.Equal(
            new[] { first, second, source }.SelectMany(d => Months.Select(m => (d.DocumentId, SourceDependencyWorld.Period(m), 1))).Order(),
            await RunsAsync(first.DocumentId, second.DocumentId, source.DocumentId));
    }

    /// <summary>
    /// A reader starts when its last source is closed, however that one ended, and not before the jobs that queue the cascade are done.
    /// Until then it says what it waits for.
    /// </summary>
    [Theory]
    [InlineData("Succeeded")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task A_reader_starts_after_its_last_source_however_that_ended(string end)
    {
        var world = new SourceDependencyWorld(Sql);
        var (link, code) = world.Link();
        var reader = await world.DocumentAsync(Months, code);
        var source = await world.DocumentAsync(Months);
        await world.BindingAsync(source.TemplateId, link);
        await FanOutAsync(source.ProjectId);

        var waiting = await RowOfAsync(reader.DocumentId);
        Assert.True(waiting.AvailableAt > DateTime.UtcNow.AddMinutes(20));
        Assert.Contains(RecalculationBatchRelease.WaitingKey, waiting.Message, StringComparison.Ordinal);
        Assert.True((await RowOfAsync(source.DocumentId)).AvailableAt < DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(0, await ReleaseAsync(source.ProjectId));

        // A change of the source is still on its way to the queue: the reader would start before the cascade it is to cover.
        await using (var host = NewHost())
        {
            await new SourceDocumentChangeHook(host.Db, Scheduler(host)).OnSucceededAsync(
                new Dictionary<long, int[]> { [source.DocumentId] = [SourceDependencyWorld.Period(11)] }, 0, CancellationToken.None);
        }

        await ExecAsync($"UPDATE itg.JobProgress SET [State] = '{end}' WHERE JobId = @id;", (await RowOfAsync(source.DocumentId)).JobId);
        Assert.Equal(0, await ReleaseAsync(source.ProjectId));

        await RunSourceChangeJobsAsync();
        var started = await RowOfAsync(reader.DocumentId);
        Assert.True(started.AvailableAt <= DateTime.UtcNow.AddSeconds(5));
        Assert.Null(started.Message);
    }

    /// <summary>A person who recalculates a waiting document does not wait: the press takes the earlier start.</summary>
    [Fact]
    public async Task A_press_on_a_waiting_document_starts_at_once()
    {
        var world = new SourceDependencyWorld(Sql);
        var (link, code) = world.Link();
        var reader = await world.DocumentAsync(Months, code);
        var source = await world.DocumentAsync(Months);
        await world.BindingAsync(source.TemplateId, link);
        await FanOutAsync(source.ProjectId);

        await using (var host = NewHost())
        {
            await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                Ecr.Application.Documents.RecalculateDocumentHandler.YearTargetOf(reader.DocumentId),
                new RecalculationRequest(source.ProjectId, reader.DocumentId, null, 1), CancellationToken.None, 1);
        }

        Assert.True((await RowOfAsync(reader.DocumentId)).AvailableAt <= DateTime.UtcNow.AddSeconds(5));
    }

    private async Task<int> ReleaseAsync(int projectId)
    {
        await using var db = Sql.CreateContext();
        return await new RecalculationBatchRelease(db).ReleaseAsync(projectId, CancellationToken.None);
    }

    private async Task<Ecr.Domain.Entities.Integration.JobProgress> RowOfAsync(long documentId)
    {
        await using var db = Sql.CreateContext();
        return await db.JobProgresses.AsNoTracking()
            .SingleAsync(p => p.DocumentId == documentId && p.TargetKey!.EndsWith("-year"));
    }

    private async Task FanOutAsync(int projectId)
    {
        await using var host = NewHost();
        await NewJob(host.Db, Scheduler(host), lease: null, queue: null).ExecuteAsync(
            new RecalculationRequest(projectId, 0, null, null, Year: SourceDependencyWorld.Year), Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    private async Task<(Host Host, ClaimedJob? Job)> ClaimAsync()
    {
        var host = NewHost();
        return (host, await host.Queue.ClaimAsync([JobLanes.Recalc], "test/batch", JobQueueLimits.DefaultLease, CancellationToken.None));
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 50; i++)
        {
            var (host, job) = await ClaimAsync();
            if (job is null)
            {
                await host.DisposeAsync();
                return;
            }

            await RunAsync(host, job);
        }

        Assert.Fail("the queue does not become empty");
    }

    /// <summary>What a worker does with a claimed job: runs it, all its months, closes the row, then the work left for after that.</summary>
    private async Task RunAsync(Host host, ClaimedJob claimed, long? changed = null)
    {
        await using var _ = host;
        for (var job = claimed; job is not null;)
        {
            await using var db = Sql.CreateContext();
            var lease = new TestLease(job.Claim);
            try
            {
                await NewJob(db, Scheduler(host), lease, host.Queue).ExecuteAsync(
                    job.PayloadJson, Substitute.For<IJobProgress>(), CancellationToken.None);
                if (changed is { } document)
                {
                    await new SourceDocumentChangeHook(host.Db, Scheduler(host)).OnSucceededAsync(
                        new Dictionary<long, int[]> { [document] = [.. Months.Select(SourceDependencyWorld.Period)] }, 0, CancellationToken.None);
                }

                Assert.True(await host.Queue.CompleteAsync(job.Claim, CancellationToken.None));
                job = null;
            }
            catch (JobContinuedException next)
            {
                Assert.True(await host.Queue.ContinueAsync(job.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
                job = await host.Queue.ClaimAsync([JobLanes.Recalc], "test/batch", JobQueueLimits.DefaultLease, CancellationToken.None);
            }

            await lease.SettledAsync();
        }
    }

    private async Task RunSourceChangeJobsAsync()
    {
        while (true)
        {
            await using var host = NewHost();
            if (await host.ClaimLaneOfAsync<IRegistryImpactRecalculationJob>() is not { } claimed)
            {
                return;
            }

            await using var db = Sql.CreateContext();
            var lease = new TestLease(claimed.Claim);
            var trigger = new CalculationTrigger(
                Scheduler(host), new PeriodStore(db, new TestClock(Now)), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db));
            await new RegistryImpactRecalculationJob(new RegistryImpactStore(db), trigger, graph: SourceDependencyWorld.Graph(db), batch: new RecalculationBatchRelease(db, lease))
                .ExecuteAsync(claimed.PayloadJson, Substitute.For<IJobProgress>(), CancellationToken.None);
            Assert.True(await host.Queue.CompleteAsync(claimed.Claim, CancellationToken.None));
            await lease.SettledAsync();
        }
    }

    /// <summary>How often each month of the documents was calculated.</summary>
    private async Task<IEnumerable<(long, int, int)>> RunsAsync(params long[] documentIds)
    {
        await using var db = Sql.CreateContext();
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId != null && r.PeriodKey != null && documentIds.Contains(r.DocumentId.Value))
            .Select(r => new { DocumentId = r.DocumentId!.Value, PeriodKey = r.PeriodKey!.Value })
            .ToListAsync();
        return runs.GroupBy(r => (r.DocumentId, r.PeriodKey)).Select(g => (g.Key.DocumentId, g.Key.PeriodKey, g.Count())).Order();
    }

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(host.Queue, new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()), new JobQueueSignal());

    private static RecalculationJob NewJob(EcrDbContext db, IBackgroundJobScheduler scheduler, IJobLeaseContext? lease, IJobQueue? queue)
    {
        var clock = new TestClock(Now);
        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db), Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<Ecr.Application.Common.ICurrentUser>(), clock);
        return new RecalculationJob(
            db, new NoopRunner(), runs, Formulas(clock), clock, jobs: scheduler, lease: lease, queue: queue,
            dependencyGraph: SourceDependencyWorld.Graph(db))
        {
            StepBudgetMs = 0,
        };
    }

    private static RecalculationService Formulas(TestClock clock)
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        return new(
            Substitute.For<ICellStore>(), rows, Substitute.For<IPeriodStore>(), Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(), Substitute.For<IFormulaEngine>(), units, Substitute.For<IRegistryStore>(),
            header, Substitute.For<IAuditWriter>(), clock, Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private sealed class NoopRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    /// <summary>The lease of a claimed job with the work it leaves for after its row is closed, as the worker runs it.</summary>
    private sealed class TestLease(JobClaimToken claim) : IJobLeaseContext
    {
        private readonly List<Func<CancellationToken, Task>> _after = [];

        public JobClaimToken? Current { get; } = claim;

        public bool TryRunAfterSettle(Func<CancellationToken, Task> work)
        {
            _after.Add(work);
            return true;
        }

        public async Task SettledAsync()
        {
            foreach (var work in _after)
            {
                await work(CancellationToken.None);
            }
        }
    }
}
