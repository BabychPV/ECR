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

        /// <summary>Another target waiting in the lane past the threshold (fairness, review MED).</summary>
        OtherTargetAged,

        /// <summary>The same, with the fairness check off (control).</summary>
        OtherTargetCheckOff,
    }

    /// <summary>Each waiter makes the press yield; the controls do not.</summary>
    /// <remarks>
    /// MUTATIONS (each turns its row red): drop the cancel check; drop the same-target check; compare the parked period with
    /// <c>&lt;</c> instead of <c>&lt;=</c> (ParkedOnDone); drop the fairness clause (OtherTargetAged).
    /// </remarks>
    [Theory]
    [InlineData(Waiter.Nothing, true)]
    [InlineData(Waiter.Cancel, false)]
    [InlineData(Waiter.SameTarget, false)]
    [InlineData(Waiter.ParkedOnDone, false)]
    [InlineData(Waiter.ParkedLater, true)]
    [InlineData(Waiter.OtherTargetAged, false)]
    [InlineData(Waiter.OtherTargetCheckOff, true)]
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

        await using (var db = Sql.CreateContext())
        {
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
                case Waiter.OtherTargetAged or Waiter.OtherTargetCheckOff:
                    await InsertWaiterAsync(db, other, $"other-{other}", null, DateTime.UtcNow.AddMinutes(-1));
                    break;
            }
        }

        try
        {
            var fairness = waiter == Waiter.OtherTargetAged ? TimeSpan.FromSeconds(2) : TimeSpan.Zero;
            var next = JsonSerializer.Serialize(PressPayload(document, 202602, full: true), Web);
            Assert.Equal(continues, await host.Queue.TryContinueInPlaceAsync(
                claim.Claim, next, 202601, fairness, CancellationToken.None));
        }
        finally
        {
            await using var cleanup = Sql.CreateContext();
            await cleanup.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId IN ({other}, {id})");
        }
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
            Assert.True(await host.Queue.TryContinueInPlaceAsync(claim.Claim, next, 202601, TimeSpan.Zero, CancellationToken.None));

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

    private static async Task InsertWaiterAsync(EcrDbContext db, string jobId, string? target, string? message, DateTime availableAt)
        => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
                                         TargetKey, [Message], Lane, AvailableAt, ReclaimCount)
            VALUES ({jobId}, N'Test.Waiter', 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                    {target}, {message}, {JobLanes.Recalc}, {availableAt}, 0)
            """);
}
