// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationYearPerPeriodCommitTests.TemplateBatch.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Review L #1412 (MED): a document of a template batch takes the QUEUE path of a per-document job — chain steps (one period,
/// the document lock and the batch row released between steps, PSS-04/D-561) and parking of a covered duplicate (PSS-06).
/// </summary>
/// <remarks>
/// MUTATION: no claim bound in the document scope (TemplateBatchRecalculationJob.RunDocumentAsync) — the document runs the
/// whole year in one go (no JobContinuedException at January), the duplicate is never parked, and the test is red.
/// </remarks>
public sealed partial class RecalculationYearPerPeriodCommitTests
{
    [Fact]
    [Trait("Finding", "TEMPLATE-BATCH-1412")]
    public async Task A_template_batch_document_runs_the_queue_chain_lock_free_between_steps_duplicate_parked()
    {
        var (builder, document) = await ArrangeAsync();
        var january = document.PeriodKey;

        await using var host = NewHost();
        var scheduler = Scheduler(host);
        var batch = new TemplateBatchRecalculationRequest(
            document.ProjectId, document.TemplateVersionId, january.Year, TemplateBatchModes.Nightly,
            new RecalculationRequest(document.ProjectId, 0, PeriodKey: null, TriggeredByUserId: null),
            [document.DocumentId], FanOutParentJobId: null, Split: false);
        var batchId = await scheduler.EnqueueCoalescedAsync<ITemplateBatchRecalculationJob>(
            TemplateBatchPlan.TargetOf(batch), batch, CancellationToken.None);

        // Dependents of March (cascade) — the same work the chain does at its March step: parked, not computed twice.
        var marchDependents = await scheduler.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
            CalculationTrigger.DependentsTargetOf(document.DocumentId, March),
            new { document.DocumentId, PeriodKey = March.Value, RecalculateSubmitted = true, SourceHop = 1 },
            CalculationTrigger.CascadeDebounce, CancellationToken.None);

        var services = new ServiceCollection();
        services.AddScoped(_ => builder.CreateContext());
        services.AddScoped<JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
        services.AddScoped<IRecalculationJob>(sp =>
        {
            var db = sp.GetRequiredService<EcrDbContext>();
            var clock = new TestClock(Now);
            return new RecalculationJob(
                db, new WritingRunner(builder, _methodologyVersionId, _unitId), RunHandler(db, clock), FormulaService(), clock,
                jobs: scheduler, lease: sp.GetRequiredService<IJobLeaseContext>(), queue: host.Queue);
        });
        await using var provider = services.BuildServiceProvider();

        // ── Step 1: January, then the batch row continues (cursor: same document, its next step).
        var step = (await ClaimAsync(host, JobLanes.Recalc))!;
        Assert.Equal(batchId, step.Claim.JobId);
        var continued = await Assert.ThrowsAsync<JobContinuedException>(() => RunBatchStepAsync(provider, scheduler, host.Queue, step));
        Assert.Equal(january.Value, continued.SettleThrough);
        var cursor = JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>(continued.PayloadJson, Web)!;
        Assert.Equal(0, cursor.Next);
        Assert.Equal(january.Value, JsonSerializer.Deserialize<RecalculationRequest>(cursor.Step!, Web)!.ChainAfter);
        Assert.Equal([january.Value], await CurrentPeriodsAsync(document.DocumentId));

        // Between steps the document lock is free (an edit of the document can go).
        await using (var lockDb = builder.CreateContext())
        {
            await using var free = await RecalculationDocumentLock.AcquireAsync(
                lockDb, document.DocumentId, TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.NotNull(free);
        }

        // The batch row is Queued again (slot released) and the duplicate is parked under it.
        Assert.True(await host.Queue.ContinueAsync(
            step.Claim, continued.PayloadJson, continued.Delay, continued.SettleThrough, CancellationToken.None));
        Assert.Equal("Queued", (await RowAsync(batchId))!.State);
        AssertParked(await RowAsync(marchDependents), batchId);

        // ── Step 2: February.
        step = (await ClaimAsync(host, JobLanes.Recalc))!;
        Assert.Equal(batchId, step.Claim.JobId);
        continued = await Assert.ThrowsAsync<JobContinuedException>(() => RunBatchStepAsync(provider, scheduler, host.Queue, step));
        Assert.Equal(February.Value, continued.SettleThrough);
        Assert.True(await host.Queue.ContinueAsync(
            step.Claim, continued.PayloadJson, continued.Delay, continued.SettleThrough, CancellationToken.None));

        // ── Step 3: March, the last: the batch finishes; the parked duplicate is closed by the March step.
        step = (await ClaimAsync(host, JobLanes.Recalc))!;
        await RunBatchStepAsync(provider, scheduler, host.Queue, step);
        Assert.True(await host.Queue.CompleteAsync(step.Claim, CancellationToken.None));

        Assert.Equal([january.Value, February.Value, March.Value], await CurrentPeriodsAsync(document.DocumentId));
        Assert.Equal("Succeeded", (await RowAsync(batchId))!.State);
        Assert.Equal("Succeeded", (await RowAsync(marchDependents))!.State);

        await using var check = builder.CreateContext();
        var perPeriod = await check.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId)
            .GroupBy(r => r.PeriodKey)
            .Select(g => g.Count())
            .ToListAsync();
        Assert.Equal([1, 1, 1], perPeriod);
    }

    /// <summary>One execution of the batch row as JobWorker runs it: lease bound to the claim, after-settle work at the end.</summary>
    private static async Task RunBatchStepAsync(
        IServiceProvider provider, IBackgroundJobScheduler scheduler, IJobQueue queue, ClaimedJob step)
    {
        var lease = new JobLeaseContext();
        lease.Bind(step.Claim);
        var job = new TemplateBatchRecalculationJob(
            provider.GetRequiredService<IServiceScopeFactory>(), scheduler, new TemplateBatchOptions(), new TestClock(Now),
            lease: lease, queue: queue);
        try
        {
            await job.ExecuteAsync(step.PayloadJson, new RecordingProgress(null), CancellationToken.None);
        }
        finally
        {
            foreach (var work in lease.TakeAfterSettle())
            {
                await work(CancellationToken.None);
            }
        }
    }
}
