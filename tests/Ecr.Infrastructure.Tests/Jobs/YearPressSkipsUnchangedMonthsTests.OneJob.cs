// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.OneJob.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR5 (integ-recalc-whole-doc-onejob): a whole-document press ran one queue step per month — each step a new claim, a new
/// job cache (the shared reads again, about 12 per month on the live copy) and a queue transition. Within the step budget
/// the next month now runs in the same execution; a waiting cell edit of the document still gets in between (D-561).
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>All six months of a full press in ONE claim when the budget allows it.</summary>
    /// <remarks>
    /// MUTATION: <c>TryContinueInPlaceAsync</c> always yields (returns 0) — red, one month per claim.
    /// </remarks>
    [Fact]
    public async Task Весь_документ_у_межах_бюджету_рахується_одним_claim()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;

        var claims = new List<List<int>>();
        await using (var host = NewHost())
        {
            await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
                PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
            List<int> steps;
            while (await StepAsync(builder, host, Press, steps = [], null))
            {
                claims.Add(steps);
            }
        }

        Assert.Single(claims);
        Assert.Equal(Months, claims[0]);
    }

    /// <summary>The source states (fingerprints of the document's sources) are read once per press, not once per month.</summary>
    /// <remarks>MUTATION: drop the memo in <c>SourceStatesAsync</c> — red, six reads.</remarks>
    [Fact]
    public async Task Стан_джерел_читається_раз_на_натискання()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;

        // The arranging press runs one month per execution (budget 0): one owner session per step, as before. Only the press
        // under test is counted.
        var sessionsBefore = _outerOwnerSessions;
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        var steps = new List<int>();
        Assert.True(await StepAsync(builder, host, Press, steps, null));

        Assert.Equal(Months, steps);
        Assert.Equal(1, _lastJob!.SourceStateReads);

        // PR5 part 2 (AC-1, integ-recalc-owner-session): one owner-read session for the whole six-month press (the owner year
        // read once). MUTATION: drop the session in RecalculationJob.ExecuteAsync — red, one per month (6).
        Assert.Equal(1, _outerOwnerSessions - sessionsBefore);
        Assert.Equal(0, _ownerSessionDepth);
    }

    /// <summary>A cell edit of the document waits in the interactive lane — the press yields after the month, as before.</summary>
    /// <remarks>MUTATION: drop the waiting-edit check in <c>DbJobQueue.TryContinueInPlaceAsync</c> — red, all months in one claim.</remarks>
    [Fact]
    public async Task Правка_комірки_що_чекає_проходить_між_місяцями()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;

        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        var claim = await ClaimAsync(host);
        Assert.NotNull(claim);

        // The edit arrives while the first month is running (a waiting edit is never claimed past, EditFirstExclusion).
        var editId = $"edit-{Guid.NewGuid():N}";
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
                                             DocumentId, Lane, AvailableAt, ReclaimCount)
                VALUES ({editId}, N'Test.Edit', 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                        SYSUTCDATETIME(), {document.DocumentId}, {JobLanes.Interactive}, DATEADD(minute, -1, SYSUTCDATETIME()), 0)
                """);
        }

        try
        {
            var first = new List<int>();
            await RunClaimedAsync(builder, host, claim, Press, first, null);
            Assert.Equal([202601], first);
        }
        finally
        {
            await using var cleanup = Sql.CreateContext();
            await cleanup.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId = {editId}");
        }
    }
}
