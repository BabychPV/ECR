using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: a part of a methodology publish that cannot be queued is settled by a recalculation of the document, and only
/// by one that covered all its months, began after the part was written and succeeded.
/// </summary>
public sealed partial class RecalculationYearPerPeriodCommitTests
{
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Year_of_the_document_settles_a_waiting_part_with_its_last_month()
    {
        var (builder, document) = await ArrangeAsync();
        var part = await AddPartAsync(document, document.PeriodKey, February, March);
        await using var host = NewHost();
        var scheduler = Scheduler(host);
        await EnqueueYearAsync(scheduler, document);

        foreach (int[] settled in new int[][] { [202601], [202601, 202602] })
        {
            var step = (await ClaimAsync(host, JobLanes.Recalc))!;
            var next = await Assert.ThrowsAsync<JobContinuedException>(() => RunStepAsync(builder, scheduler, host.Queue, step));
            Assert.True(await host.Queue.ContinueAsync(step.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
            var waiting = await PartAsync(part);
            Assert.Null(waiting.DispatchedAt);
            Assert.Equal(settled, SettledOf(waiting));
        }

        var last = (await ClaimAsync(host, JobLanes.Recalc))!;
        await RunStepAsync(builder, scheduler, host.Queue, last);
        var closed = await PartAsync(part);
        Assert.Equal(Now, closed.DispatchedAt);
        Assert.StartsWith("Settled by run ", closed.LastError, StringComparison.Ordinal);

        // The dispatcher finds nothing to do: no second recalculation of the year.
        await using var db = builder.CreateContext();
        var outbox = new RecalcOutbox(db, Substitute.For<IServiceScopeFactory>(), new TestClock(Now.AddDays(1)));
        Assert.Equal(0, await outbox.DispatchOnceAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Months_recalculated_one_by_one_settle_the_part_together()
    {
        var (builder, document) = await ArrangeAsync();
        var part = await AddPartAsync(document, document.PeriodKey, February, March);

        foreach (var month in new[] { March, document.PeriodKey })
        {
            await RunMonthAsync(builder, document, month);
            Assert.Null((await PartAsync(part)).DispatchedAt);
        }

        // The same month again adds nothing.
        await RunMonthAsync(builder, document, March);
        Assert.Equal([202601, 202603], SettledOf(await PartAsync(part)));

        await RunMonthAsync(builder, document, February);
        Assert.NotNull((await PartAsync(part)).DispatchedAt);
    }

    /// <summary>A recalculation that changed nothing leaves no run of its own: the part names the run that is there.</summary>
    /// <remarks>MUTATION: the reason of the part is written with <c>run.Id</c> - red.</remarks>
    [Fact]
    [Trait("Requirement", "H20")]
    public async Task A_part_settled_without_a_change_names_a_run_that_exists()
    {
        var (builder, document) = await ArrangeAsync();
        await RunMonthAsync(builder, document, March);
        var part = await AddPartAsync(document, March);

        await RunMonthAsync(builder, document, March, runner: new KeepingRunner(builder, _methodologyVersionId, _unitId));

        var closed = await PartAsync(part);
        Assert.NotNull(closed.DispatchedAt);
        await using var db = builder.CreateContext();
        var current = await db.CalculationRuns.AsNoTracking()
            .SingleAsync(r => r.DocumentId == document.DocumentId && r.PeriodKey == March.Value && r.Status == CalculationRun.CurrentStatus);

        // Otherwise the test would say nothing: the run of the first calculation is the one that stayed.
        Assert.NotEqual(current.Id, ModuleProfile.LastCalculationOf(current.Id, current.ModulesProfileJson));
        Assert.StartsWith($"Settled by run {current.Id}:", closed.LastError, StringComparison.Ordinal);
    }

    /// <summary>A month which no recalculation may write now is not waited for: the job of the part would leave it out as well.</summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Approved_month_does_not_keep_the_part()
    {
        var (builder, document) = await ArrangeAsync();
        await using (var db = builder.CreateContext())
        {
            var approval = new ApprovalState(document.DocumentId, document.SheetDefId, February.Value);
            db.ApprovalStates.Add(approval);
            db.Entry(approval).Property(a => a.Status).CurrentValue = Domain.Enums.DocumentStatus.Approved;
            await db.SaveChangesAsync();
        }

        var part = await AddPartAsync(document, February, March);
        await RunMonthAsync(builder, document, March);
        Assert.NotNull((await PartAsync(part)).DispatchedAt);
    }

    /// <summary>One sheet is not the document, and a run that fails changes nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Run_of_one_sheet_or_a_failed_one_leaves_the_part(bool oneSheet)
    {
        var (builder, document) = await ArrangeAsync();
        var part = await AddPartAsync(document, March);
        var before = await PartAsync(part);

        if (oneSheet)
        {
            await RunMonthAsync(builder, document, March, sheetDefId: document.SheetDefId);
        }
        else
        {
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<Exception>(
                () => RunMonthAsync(builder, document, March, runner: new CancellingRunner(cancel, driverError: true)));
        }

        var after = await PartAsync(part);
        Assert.Equal((null, before.PayloadJson, before.LastError), (after.DispatchedAt, after.PayloadJson, after.LastError));
    }

    /// <summary>
    /// The run read its inputs before the publish: a part that appears, or is renewed by a second publish, or is taken by the dispatcher
    /// while the run goes on, stays as it is.
    /// </summary>
    [Theory]
    [InlineData("new")]
    [InlineData("renewed")]
    [InlineData("claimed")]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Run_that_began_before_the_publish_leaves_the_part(string meanwhile)
    {
        var (builder, document) = await ArrangeAsync();
        long? part = meanwhile == "new" ? null : await AddPartAsync(document, March);
        PublishRecalculationPart same = new(document.DocumentId, 2026, [March.Value], 1);
        async Task MeanwhileAsync()
        {
            await using var db = builder.CreateContext();
            if (meanwhile == "claimed")
            {
                await db.Database.ExecuteSqlAsync($"UPDATE itg.RecalcOutbox SET ClaimedUntil = {Now.AddMinutes(2)}, Attempts = 6 WHERE Id = {part}");
                return;
            }

            var outbox = new RecalcOutbox(db, Substitute.For<IServiceScopeFactory>(), new TestClock(Now));
            await outbox.AddDueAsync(RecalcIntents.MethodologyDocument, [RecalcIntents.ForMethodologyDocument(same)], CancellationToken.None);
        }

        await RunMonthAsync(
            builder, document, March, runner: new MeanwhileRunner(new WritingRunner(builder, _methodologyVersionId, _unitId), MeanwhileAsync));

        await using var read = builder.CreateContext();
        var key = RecalcIntents.ForMethodologyDocument(same).DedupKey;
        var left = await read.RecalcOutbox.AsNoTracking().SingleAsync(i => i.DedupKey == key);
        Assert.Equal(part ?? left.Id, left.Id);
        Assert.Null(left.DispatchedAt);
        Assert.Empty(SettledOf(left));

        // The control: the next recalculation has seen the publish.
        if (meanwhile != "claimed")
        {
            await RunMonthAsync(builder, document, March);
            Assert.NotNull((await PartAsync(left.Id)).DispatchedAt);
        }
    }

    /// <summary>The months settled for the first publish have the numbers of the first version: the second publish starts from nothing.</summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Second_publish_takes_back_the_settled_months()
    {
        var (builder, document) = await ArrangeAsync();
        var part = await AddPartAsync(document, February, March);
        await RunMonthAsync(builder, document, February);
        Assert.Equal([202602], SettledOf(await PartAsync(part)));

        await using (var db = builder.CreateContext())
        {
            await new RecalcOutbox(db, Substitute.For<IServiceScopeFactory>(), new TestClock(Now)).AddDueAsync(
                RecalcIntents.MethodologyDocument,
                [RecalcIntents.ForMethodologyDocument(new(document.DocumentId, 2026, [202602, 202603], 2))], CancellationToken.None);
        }

        var renewed = await PartAsync(part);
        Assert.Empty(SettledOf(renewed));
        Assert.Equal(2, RecalcIntents.Read<PublishRecalculationPart>(renewed.PayloadJson).MethodologyId);
        await RunMonthAsync(builder, document, March);
        Assert.Null((await PartAsync(part)).DispatchedAt);
    }

    private static Task<string> EnqueueYearAsync(DbBackgroundJobScheduler scheduler, TestDocument document)
        => scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearTargetOf(document.DocumentId),
            new { document.DocumentId, PeriodKey = (int?)null, TriggeredByUserId = (int?)null }, CancellationToken.None);

    private async Task RunMonthAsync(
        TestDocumentBuilder builder, TestDocument document, PeriodKey month, int? sheetDefId = null, ICalculationRunner? runner = null)
    {
        await using var host = NewHost();
        var scheduler = Scheduler(host);
        await scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.TargetOf(document.DocumentId, month),
            new { document.DocumentId, PeriodKey = month.Value, TriggeredByUserId = 7, SheetDefId = sheetDefId }, CancellationToken.None, 7);
        var step = (await ClaimAsync(host, JobLanes.Recalc))!;
        try
        {
            await RunStepAsync(builder, scheduler, host.Queue, step, runner: runner);
        }
        finally
        {
            Assert.True(await host.Queue.CompleteAsync(step.Claim, CancellationToken.None));
        }
    }

    /// <summary>A part that has failed five times; its next attempt is in ten minutes.</summary>
    private async Task<long> AddPartAsync(TestDocument document, params PeriodKey[] months)
    {
        var intent = RecalcIntents.ForMethodologyDocument(new(document.DocumentId, 2026, [.. months.Select(m => m.Value)], 1));
        await using var db = Sql.CreateContext();
        var ids = await db.Database.SqlQuery<long>($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, LastError)
            OUTPUT inserted.Id AS Value
            VALUES ({intent.Kind}, {intent.DedupKey}, {intent.PayloadJson}, {Now.AddHours(-1)}, {Now.AddMinutes(10)}, 5, N'synthetic failure')
            """).ToListAsync();
        return ids.Single();
    }

    private async Task<RecalcOutboxItem> PartAsync(long id)
    {
        await using var db = Sql.CreateContext();
        return await db.RecalcOutbox.AsNoTracking().SingleAsync(i => i.Id == id);
    }

    private static IReadOnlyList<int> SettledOf(RecalcOutboxItem part)
        => RecalcIntents.Read<PublishRecalculationPart>(part.PayloadJson).SettledPeriodKeys ?? [];

    /// <summary>Gives the numbers of <see cref="WritingRunner"/> and, as the real one does, does not write what the present run holds already.</summary>
    private sealed class KeepingRunner(TestDocumentBuilder builder, int versionId, int unitId) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            await using var db = builder.CreateContext();
            var store = new CalculationResultStore(db, new TestClock(Now));
            List<CalculationOutput> outputs =
            [
                new CalculationOutput(documentId, "R-1", [new CalculationOutputValue(versionId, null, "tons", periodKey.Sequence, unitId)], []),
            ];
            if (!await store.KeepUnchangedAsync(calculationRunId, outputs, Ecr.Domain.Enums.TraceLevel.Full, ct))
            {
                await store.WriteResultsAsync(calculationRunId, outputs, ct);
                await db.SaveChangesAsync(ct);
            }

            return new ModuleProfile();
        }
    }

    /// <summary>Something happens after the run has begun and before its month is switched.</summary>
    private sealed class MeanwhileRunner(ICalculationRunner inner, Func<Task> meanwhile) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            await meanwhile();
            return await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, ct);
        }
    }
}
