// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationYearPerPeriodCommitTests.TemplateBatchInPlace.cs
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
/// Review L #1412 (HIGH, conflict with #1366/PR5): a document of a template batch runs under the batch's claim, and an
/// in-place continuation (<see cref="IJobQueue.TryContinueInPlaceAsync"/>) rewrites the claimed row's payload. The document
/// scope therefore refuses in-place continuation (<see cref="IJobLeaseContext.AllowsInPlaceContinuation"/>) even with a
/// step budget: the batch row keeps its own payload (DocumentIds, cursor) after every step and after a re-claim.
/// </summary>
/// <remarks>
/// MUTATION: TemplateBatchRecalculationJob binds the document scope with <c>allowsInPlaceContinuation: true</c> (or
/// RecalculationJob ignores the flag) — the document runs all months in place under the batch claim, the row's payload
/// becomes one document's request, no JobContinuedException is thrown, and the test is red.
/// </remarks>
public sealed partial class RecalculationYearPerPeriodCommitTests
{
    [Fact]
    [Trait("Finding", "TEMPLATE-BATCH-1412-HIGH")]
    public async Task A_template_batch_document_never_continues_in_place_and_the_batch_payload_survives_a_yield_and_a_reclaim()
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

        var services = new ServiceCollection();
        services.AddScoped(_ => builder.CreateContext());
        services.AddScoped<JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
        services.AddScoped<IRecalculationJob>(sp =>
        {
            var db = sp.GetRequiredService<EcrDbContext>();
            var clock = new TestClock(Now);

            // A generous step budget and no fairness yield: a per-document job would run all three months in place.
            return new RecalculationJob(
                db, new WritingRunner(builder, _methodologyVersionId, _unitId), RunHandler(db, clock), FormulaService(), clock,
                jobs: scheduler, lease: sp.GetRequiredService<IJobLeaseContext>(), queue: host.Queue)
            {
                StepBudgetMs = 600_000,
                YieldToQueuedAfterMs = 0,
            };
        });
        await using var provider = services.BuildServiceProvider();

        // ── Step 1: January only — the document yields through the batch, not in place.
        var step = (await ClaimAsync(host, JobLanes.Recalc))!;
        Assert.Equal(batchId, step.Claim.JobId);
        var continued = await Assert.ThrowsAsync<JobContinuedException>(() => RunBatchStepAsync(provider, scheduler, host.Queue, step));
        Assert.Equal(january.Value, continued.SettleThrough);
        Assert.Equal([january.Value], await CurrentPeriodsAsync(document.DocumentId));

        // The row still holds the batch payload (nothing rewrote it during the step).
        var stored = await StoredBatchAsync(batchId);
        Assert.Equal([document.DocumentId], stored.DocumentIds);
        Assert.Null(stored.Step);

        // ── The process dies before the row settles: its lease runs out and the batch is claimed again.
        await ExpireLeaseFirstAsync(batchId);
        step = (await ClaimAsync(host, JobLanes.Recalc))!;
        Assert.Equal(batchId, step.Claim.JobId);
        var reclaimed = JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>(step.PayloadJson!, Web)!;
        Assert.Equal([document.DocumentId], reclaimed.DocumentIds);
        Assert.Equal(TemplateBatchModes.Nightly, reclaimed.Mode);

        // ── The re-claimed batch resumes; every step yields through the batch cursor, the row keeps DocumentIds.
        for (var guard = 0; ; guard++)
        {
            Assert.True(guard < 6, "the batch did not finish");
            try
            {
                await RunBatchStepAsync(provider, scheduler, host.Queue, step);
                Assert.True(await host.Queue.CompleteAsync(step.Claim, CancellationToken.None));
                break;
            }
            catch (JobContinuedException next)
            {
                var cursor = JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>(next.PayloadJson, Web)!;
                Assert.Equal([document.DocumentId], cursor.DocumentIds);
                Assert.NotNull(cursor.Step);
                Assert.True(await host.Queue.ContinueAsync(
                    step.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
                Assert.Equal([document.DocumentId], (await StoredBatchAsync(batchId)).DocumentIds);
                step = (await ClaimAsync(host, JobLanes.Recalc))!;
                Assert.Equal(batchId, step.Claim.JobId);
            }
        }

        Assert.Equal([january.Value, February.Value, March.Value], await CurrentPeriodsAsync(document.DocumentId));
        Assert.Equal("Succeeded", (await RowAsync(batchId))!.State);
    }

    private async Task<TemplateBatchRecalculationRequest> StoredBatchAsync(string jobId)
        => JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>((await RowAsync(jobId))!.Payload!, Web)!;

    /// <summary>Simulates a dead worker: the lease ran out; AvailableAt puts the row first among expired leases.</summary>
    private async Task ExpireLeaseFirstAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE itg.JobProgress
            SET LeaseUntil = DATEADD(second, -1, SYSUTCDATETIME()), AvailableAt = CAST(N'2000-01-01' AS datetime2(3))
            WHERE JobId = {jobId}
            """);
    }
}
