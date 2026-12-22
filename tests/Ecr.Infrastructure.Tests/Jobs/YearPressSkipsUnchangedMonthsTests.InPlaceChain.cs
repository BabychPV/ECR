// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.InPlaceChain.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR5 evidence (card integ-recalc-whole-doc-onejob, AC-3 and AC-6): the rules of the press hold on the NEW chain — the steps
/// run in place in one claim (<c>RecalculationJob.ExecuteAsync</c> → <c>TryContinueInPlaceAsync</c>), not one claim per month.
/// </summary>
/// <remarks>
/// MUTATIONS (run 21.12, each builds, results in the card): (1) extend with later readers without checking the step's numbers
/// (<c>stepNumbersChanged ?? stepFormulasChanged</c> → <c>true</c>) — red <c>Натискання_місяця_без_змін…</c> only;
/// (2) <c>ExecuteAsync</c> never continues in place (budget check → <c>true</c>) — red the four tests that expect more than one step
/// in one claim; (3) <c>SkippedScopesAsync</c> returns an empty set (approved months not skipped) — red
/// <c>Весь_документ_на_місці_пропускає_погоджений…</c> only. (<c>ApprovedStatePeriodsAsync</c> / <c>ApprovedSheetsAsync</c> empty
/// stay green: the month is dropped from the scope before they are asked.)
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>AC-6 (S1): a month press without changes does not wake later readers of its computed numbers — on the new chain.</summary>
    [Fact]
    public async Task Натискання_місяця_без_змін_на_місці_не_будить_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);
        _stepBudget = 600_000;

        var claims = await ClaimsOfPressAsync(builder, document, screen: 202603, full: false);

        Assert.Equal([202603], Assert.Single(claims));
        Assert.Empty(await QueuedOfDocumentAsync(document.DocumentId));
    }

    /// <summary>AC-6 (lesson 457): a real change of the screen month's numbers wakes its later readers — in the same claim.</summary>
    [Fact]
    public async Task Змінені_числа_місяця_на_місці_будять_пізніших_читачів_в_одному_claim()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);
        _valueShift = 1;
        _stepBudget = 600_000;

        var claims = await ClaimsOfPressAsync(builder, document, screen: 202603, full: false);

        Assert.Equal([202603, 202604, 202605, 202606], Assert.Single(claims));
    }

    /// <summary>
    /// AC-6 for the whole-document press: every month once, in one claim, and nothing woken after it — the readers are later
    /// steps of the same press, so no reader pass is queued (with and without changed numbers).
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Весь_документ_на_місці_не_будить_читачів_після_себе(int shift)
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);
        _valueShift = shift;
        _stepBudget = 600_000;

        var claims = await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);

        Assert.Equal(Months, Assert.Single(claims));
        Assert.Equal(Months.Length - 1, _lastJob!.InPlaceSteps);
        Assert.Empty(await QueuedOfDocumentAsync(document.DocumentId));
    }

    /// <summary>
    /// AC-3: the whole-document press on the new chain computes every month that is not approved and never the approved one (B79):
    /// one claim, the approved month is not a step.
    /// </summary>
    [Fact]
    public async Task Весь_документ_на_місці_пропускає_погоджений_місяць_і_рахує_решту()
    {
        var (builder, document) = await ArrangeAsync();
        await using (var db = builder.CreateContext())
        {
            var approval = new ApprovalState(document.DocumentId, document.SheetDefId, 202604);
            approval.Submit(userId: 5, Press);
            approval.Approve(userId: 6, Press);
            db.ApprovalStates.Add(approval);
            await db.SaveChangesAsync();
        }

        _stepBudget = 600_000;
        var before = await MaxRunIdAsync();

        var claims = await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);

        Assert.Equal([202601, 202602, 202603, 202605, 202606], Assert.Single(claims));
        Assert.Equal(4, _lastJob!.InPlaceSteps);
        Assert.DoesNotContain(202604, await NewRunPeriodsAsync(document.DocumentId, before));
    }

    /// <summary>Runs one press to the end; returns the months computed by each claim.</summary>
    private async Task<List<List<int>>> ClaimsOfPressAsync(
        Ecr.TestKit.TestDocumentBuilder builder, Ecr.TestKit.TestDocument document, int screen, bool full)
    {
        var claims = new List<List<int>>();
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, screen, full), CancellationToken.None, Presser);
        List<int> steps;
        while (await StepAsync(builder, host, Press, steps = [], null))
        {
            claims.Add(steps);
        }

        return claims;
    }

    /// <summary>Jobs still waiting for the document after the press (reader passes would be here).</summary>
    private async Task<List<string>> QueuedOfDocumentAsync(long documentId)
    {
        await using var db = Sql.CreateContext();
        return await db.Database
            .SqlQuery<string>($"SELECT JobId AS [Value] FROM itg.JobProgress WHERE DocumentId = {documentId} AND [State] = 'Queued'")
            .ToListAsync();
    }
}
