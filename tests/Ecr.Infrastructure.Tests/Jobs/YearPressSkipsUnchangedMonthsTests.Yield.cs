// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.Yield.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR5 review #1366: every yield branch of <c>DbJobQueue.TryContinueInPlaceAsync</c> and the crash resume from the payload an
/// in-place continuation stored.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>What waits for the running press when its step ends.</summary>
    public enum Waiter
    {
        /// <summary>Nothing — the step continues in place (control).</summary>
        Nothing,

        /// <summary>A cancel request of the press.</summary>
        Cancel,

        /// <summary>A queued job on the press's own target (it absorbs the chain).</summary>
        SameTarget,

        /// <summary>A job the press parked on the period it just computed.</summary>
        ParkedOnDone,

        /// <summary>A job parked on a later period (control: it waits for the press).</summary>
        ParkedLater,

        /// <summary>A person's job of another target waiting past the threshold (fairness, review MED).</summary>
        PersonAged,

        /// <summary>A recalculation after an edit (<c>…-auto</c>) waiting past the threshold.</summary>
        AfterEditAged,

        /// <summary>A source cascade that a person's edit caused.</summary>
        CascadeOfPersonEdit,

        /// <summary>A system cascade, one minute old: past the threshold for a person's work and for a system job.</summary>
        SystemCascadeAged,

        /// <summary>A system cascade, ten seconds old (control: a system job waits 30 s).</summary>
        SystemCascadeYoung,

        /// <summary>A system chain between its own steps, one minute old (control: chains do not stop each other every month).</summary>
        StartedChainAged,

        /// <summary>A reader pass carries the author of its press but is a system job; ten seconds old (control).</summary>
        ReaderPassYoung,

        /// <summary>A person's job, with both fairness checks off (control).</summary>
        OtherTargetCheckOff,

        /// <summary>An aged fan-out child: the yield frees no room under its cap (control, re-review LOW).</summary>
        AgedFanOutChild,

        /// <summary>An aged job of a document that runs elsewhere: it cannot be claimed (control, re-review LOW).</summary>
        AgedDocumentRunningElsewhere,
    }

    /// <summary>Each waiter makes the press yield; the controls do not.</summary>
    /// <remarks>
    /// MUTATIONS (each turns its row red): drop the cancel check; drop the same-target check; compare the parked period with
    /// <c>&lt;</c> instead of <c>&lt;=</c> (ParkedOnDone); drop the person branch (PersonAged, AfterEditAged, CascadeOfPersonEdit are
    /// "system" and one second old); drop the system branch (SystemCascadeAged); count a system job as a person's
    /// (SystemCascadeYoung, ReaderPassYoung); drop the fan-out or the running-document filter (AgedFanOutChild,
    /// AgedDocumentRunningElsewhere).
    /// </remarks>
    [Theory]
    [InlineData(Waiter.Nothing, true)]
    [InlineData(Waiter.Cancel, false)]
    [InlineData(Waiter.SameTarget, false)]
    [InlineData(Waiter.ParkedOnDone, false)]
    [InlineData(Waiter.ParkedLater, true)]
    [InlineData(Waiter.PersonAged, false)]
    [InlineData(Waiter.AfterEditAged, false)]
    [InlineData(Waiter.CascadeOfPersonEdit, false)]
    [InlineData(Waiter.SystemCascadeAged, false)]
    [InlineData(Waiter.SystemCascadeYoung, true)]
    [InlineData(Waiter.StartedChainAged, true)]
    [InlineData(Waiter.ReaderPassYoung, true)]
    [InlineData(Waiter.OtherTargetCheckOff, true)]
    [InlineData(Waiter.AgedFanOutChild, true)]
    [InlineData(Waiter.AgedDocumentRunningElsewhere, true)]
    public async Task Крок_поступається_тому_хто_чекає(Waiter waiter, bool continues)
    {
        var (_, document) = await ArrangeAsync();
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        var claim = await ClaimAsync(host);
        Assert.NotNull(claim);
        var id = claim.Claim.JobId;
        var other = $"waiter-{Guid.NewGuid():N}";
        var runner = $"runner-{Guid.NewGuid():N}";

        await using (var db = Sql.CreateContext())
        {
            // The running chain is a system one here: a person's press stops for another press only (DbJobQueueOrderTests).
            // Its place is a minute old, so that "gave it up" below cannot fall into the same millisecond.
            await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.JobProgress SET CreatedByUserId = NULL, AvailableAt = DATEADD(minute, -1, AvailableAt) WHERE JobId = {id}");
            var target = await db.Database
                .SqlQuery<string>($"SELECT TargetKey AS [Value] FROM itg.JobProgress WHERE JobId = {id}")
                .SingleAsync();
            var parked = JsonSerializer.Serialize(new
            {
                k = IJobQueue.ParkedMessageKey,
                p = new { jobId = id, period = waiter == Waiter.ParkedLater ? 202603 : 202601 },
            });
            switch (waiter)
            {
                case Waiter.Cancel:
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE itg.JobProgress SET CancelRequestedAt = SYSUTCDATETIME() WHERE JobId = {id}");
                    break;
                case Waiter.SameTarget:
                    await InsertWaiterAsync(db, other, target, null, DateTime.UtcNow.AddMinutes(-1));
                    break;
                case Waiter.ParkedOnDone or Waiter.ParkedLater:
                    await InsertWaiterAsync(db, other, null, parked, new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));
                    break;
                case Waiter.PersonAged:
                    await InsertWaiterAsync(db, other, $"other-{other}", null, DateTime.UtcNow.AddSeconds(-10), user: Presser);
                    break;
                case Waiter.OtherTargetCheckOff:
                    await InsertWaiterAsync(db, other, $"other-{other}", null, DateTime.UtcNow.AddMinutes(-1), user: Presser);
                    break;
                case Waiter.AfterEditAged:
                    await InsertWaiterAsync(db, other, $"{other}-auto", null, DateTime.UtcNow.AddSeconds(-10));
                    break;
                case Waiter.CascadeOfPersonEdit:
                    await InsertWaiterAsync(
                        db, other, $"{other}-dependents", null, DateTime.UtcNow.AddSeconds(-10), payload: """{"personEdit":true}""");
                    break;
                case Waiter.SystemCascadeAged or Waiter.SystemCascadeYoung:
                    await InsertWaiterAsync(
                        db, other, $"{other}-dependents", null,
                        DateTime.UtcNow.AddSeconds(waiter == Waiter.SystemCascadeAged ? -60 : -10), payload: """{"personEdit":false}""");
                    break;
                case Waiter.StartedChainAged:
                    await InsertWaiterAsync(
                        db, other, $"other-{other}", null, DateTime.UtcNow.AddMinutes(-1), payload: """{"chainAfter":202601}""");
                    break;
                case Waiter.ReaderPassYoung:
                    await InsertWaiterAsync(
                        db, other, $"other-{other}", null, DateTime.UtcNow.AddSeconds(-10), payload: """{"foreignOwnerPass":true}""",
                        user: Presser);
                    break;
                case Waiter.AgedFanOutChild:
                    await InsertWaiterAsync(
                        db, other, $"other-{other}", null, DateTime.UtcNow.AddMinutes(-1), payload: """{"fanOutParentJobId":"parent"}""");
                    break;
                case Waiter.AgedDocumentRunningElsewhere:
                    var foreignDocument = document.DocumentId + 1_000_000;
                    await InsertWaiterAsync(db, other, $"other-{other}", null, DateTime.UtcNow.AddMinutes(-1), documentId: foreignDocument);
                    await InsertWaiterAsync(
                        db, runner, $"other-{runner}", null, DateTime.UtcNow.AddMinutes(-2), documentId: foreignDocument, state: "Running");
                    break;
            }
        }

        try
        {
            var fairness = waiter is Waiter.OtherTargetCheckOff or < Waiter.PersonAged
                ? default
                : new QueueYieldRule(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
            var next = JsonSerializer.Serialize(PressPayload(document, 202602, full: true), Web);
            var placeBefore = await FifoPlaceAsync(id);
            var decision = await host.Queue.TryContinueInPlaceAsync(claim.Claim, next, 202601, fairness, CancellationToken.None);
            Assert.Equal(continues, decision.Continues);
            Assert.Equal(ReasonOf(waiter), decision.Reason);
            Assert.Equal(decision.Reason is "person" or "system" ? other : null, decision.WaiterJobId);

            // A fairness yield gives up the chain's FIFO place, so the waiter is claimed before the continuation; the other
            // yields keep it (review H2). MUTATION: keep AvailableAt on the fairness yield — red (PersonAged, SystemCascadeAged).
            Assert.Equal(decision.Reason is "person" or "system", await FifoPlaceAsync(id) > placeBefore);
        }
        finally
        {
            await using var cleanup = Sql.CreateContext();
            await cleanup.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId IN ({other}, {runner}, {id})");
        }
    }

    private static string? ReasonOf(Waiter waiter) => waiter switch
    {
        Waiter.Cancel => "cancel",
        Waiter.SameTarget => "target",
        Waiter.ParkedOnDone => "parked",
        Waiter.PersonAged or Waiter.AfterEditAged or Waiter.CascadeOfPersonEdit => "person",
        Waiter.SystemCascadeAged => "system",
        _ => null,
    };

    /// <summary>
    /// Starvation: the chain has used up its time and a system cascade has waited 30 s. The next claim takes the cascade, not the
    /// chain; without such a waiter the chain keeps its place and is taken again at once (review H2).
    /// </summary>
    /// <remarks>MUTATION: a claim that ends by its budget keeps its place whoever waits - red (row <c>true</c>).</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_that_used_up_its_time_lets_an_old_system_cascade_go_first(bool cascadeIsOld)
    {
        var (_, document) = await ArrangeAsync();
        await using var host = NewHost();
        var claim = await ClaimedPressAsync(host, document);
        var id = claim.Claim.JobId;
        var cascade = $"waiter-{Guid.NewGuid():N}";
        try
        {
            await using (var db = Sql.CreateContext())
            {
                // The press is older than the cascade, as in a batch: by FIFO alone the chain would be taken again and again.
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE itg.JobProgress SET AvailableAt = DATEADD(minute, -5, SYSUTCDATETIME()), CreatedByUserId = NULL WHERE JobId = {id}");
                await InsertWaiterAsync(
                    db, cascade, $"{cascade}-dependents", null, DateTime.UtcNow.AddSeconds(cascadeIsOld ? -60 : -10));
            }

            var next = JsonSerializer.Serialize(PressPayload(document, 202602, full: true), Web);
            var rule = new QueueYieldRule(
                TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), BudgetSpent: true);
            var decision = await host.Queue.TryContinueInPlaceAsync(claim.Claim, next, 202601, rule, CancellationToken.None);

            Assert.False(decision.Continues);
            Assert.Equal(cascadeIsOld ? "system" : "budget", decision.Reason);
            Assert.True(await host.Queue.ContinueAsync(claim.Claim, next, TimeSpan.Zero, 202601, CancellationToken.None));
            Assert.Equal(cascadeIsOld ? cascade : id, (await ClaimAsync(host))?.Claim.JobId);
        }
        finally
        {
            await using var cleanup = Sql.CreateContext();
            await cleanup.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId IN ({cascade}, {id})");
        }
    }

    /// <summary>
    /// The setting (30 s by default) reaches the queue at every month boundary, whatever time the chain has held its slot; past its
    /// budget the claim ends.
    /// </summary>
    [Theory]
    [InlineData(5, 10_000, false)]
    [InlineData(11, 10_000, true)]
    public async Task Yield_rule_of_a_chain(int heldSeconds, int budgetMs, bool budgetSpent)
    {
        var (builder, _) = await ArrangeAsync();
        await using var db = builder.CreateContext();
        _stepBudget = budgetMs;
        var rule = NewJob(builder, db, Press, null, null, null).YieldRule(TimeSpan.FromSeconds(heldSeconds));

        Assert.Equal(
            new QueueYieldRule(TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), budgetSpent), rule);
    }

    /// <summary>
    /// The process dies after an in-place continuation: the lease expires and the claim takes the row again with the NEXT
    /// step's payload — the press resumes from the month after the last finished one, not from the start.
    /// </summary>
    /// <remarks>MUTATION: the in-place continuation does not store the next payload — red, the original press payload.</remarks>
    [Fact]
    public async Task Збій_після_кроку_на_місці_продовжує_з_наступного_кроку()
    {
        var (_, document) = await ArrangeAsync();
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        var claim = await ClaimAsync(host);
        Assert.NotNull(claim);
        var id = claim.Claim.JobId;
        var next = JsonSerializer.Serialize(PressPayload(document, 202602, full: true), Web);

        try
        {
            Assert.True((await host.Queue.TryContinueInPlaceAsync(claim.Claim, next, 202601, default, CancellationToken.None)).Continues);

            // The process dies: nobody completes or continues the row; its lease runs out. AvailableAt puts it first among
            // expired leases other tests may leave in the shared queue.
            await using (var db = Sql.CreateContext())
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE itg.JobProgress
                    SET LeaseUntil = DATEADD(second, -1, SYSUTCDATETIME()), AvailableAt = CAST(N'2000-01-01' AS datetime2(3))
                    WHERE JobId = {id}
                    """);
            }

            var again = await ClaimAsync(host);
            Assert.NotNull(again);
            Assert.Equal(id, again.Claim.JobId);
            Assert.Equal(next, again.PayloadJson);
        }
        finally
        {
            await using var cleanup = Sql.CreateContext();
            await cleanup.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId = {id}");
        }
    }

    private async Task<DateTime> FifoPlaceAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        return await db.Database
            .SqlQuery<DateTime>($"SELECT AvailableAt AS [Value] FROM itg.JobProgress WHERE JobId = {jobId}")
            .SingleAsync();
    }

    private static async Task InsertWaiterAsync(
        EcrDbContext db, string jobId, string? target, string? message, DateTime availableAt, string? payload = null,
        long? documentId = null, string state = "Queued", int? user = null)
        => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
                                         TargetKey, [Message], Payload, DocumentId, Lane, AvailableAt, ReclaimCount, CreatedByUserId)
            VALUES ({jobId}, N'Test.Waiter', {state}, 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                    {target}, {message}, {payload}, {documentId}, {JobLanes.Recalc}, {availableAt}, 0, {user})
            """);
}
