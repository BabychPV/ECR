// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobSheetScopeResultsTests.Dying.cs
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// G10: the numbers of a submitted sheet have changed, and the process ends before it writes the mark. The next calculation finds nothing changed, so
/// the approver would never learn it.
/// </summary>
public sealed partial class RecalculationJobSheetScopeResultsTests
{
    /// <summary>Submitted when the numbers changed: marked by the next process, also when the sheet was approved in between; nothing is calculated.</summary>
    /// <remarks>MUTATION: leave the submitted sheets out of the intent - red, no mark.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G10")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_submitted_sheet_whose_numbers_changed_is_marked_by_the_next_process(bool approvedMeanwhile)
    {
        await DyingCalculation.ClearOutboxAsync(sql);
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await using (var db = arranged.Builder.CreateContext())
        {
            var state = new ApprovalState(arranged.Document.DocumentId, arranged.SecondSheetId, arranged.Document.PeriodKey.Value);
            state.Submit(userId: 5, Now.AddMinutes(-5));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var clock = new TestClock(Now);
        var dies = new DyingCalculation.DiesAfterSwitch();
        await using (var process = DyingCalculation.Process(sql, clock, dies))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => DyingCalculation.RunAsync(
                process, SheetRequest(arranged, sheetDefId: null), new WritingRunner(arranged, 2_000m), db => RunHandler(db, clock), FormulaService())));
        }

        Assert.True(dies.Dead, "precondition: the calculation got past the switch");
        Assert.Equal(["A|2001", "B|2001"], await ShapeAsync(arranged));
        Assert.Equal(0, await MarksAsync(arranged, arranged.SecondSheetId));

        if (approvedMeanwhile)
        {
            await using var db = arranged.Builder.CreateContext();
            var state = await db.ApprovalStates.SingleAsync(
                a => a.DocumentId == arranged.Document.DocumentId && a.SheetDefId == arranged.SecondSheetId);
            state.Approve(userId: 6, Now.AddSeconds(30));
            await db.SaveChangesAsync();
        }

        clock.Advance(RecalcOutbox.CallerGrace + TimeSpan.FromSeconds(1));
        await using var next = DyingCalculation.Process(sql, clock);
        await DyingCalculation.DispatchAsync(next);

        Assert.Equal(1, await MarksAsync(arranged, arranged.SecondSheetId));
        Assert.Equal(0, await MarksAsync(arranged, arranged.Document.SheetDefId));
        Assert.Equal(["A|2001", "B|2001"], await ShapeAsync(arranged));
        await using var read = arranged.Builder.CreateContext();
        var own = FormattableString.Invariant($"~doc{arranged.Document.DocumentId}-");
        Assert.False(await read.JobProgresses.AsNoTracking().AnyAsync(p => p.TargetKey!.Contains(own)));
        Assert.Equal(0, await DyingCalculation.OutboxAsync(sql, "DispatchedAt IS NULL"));
    }

    private static async Task<int> MarksAsync(Arranged arranged, int sheetDefId)
    {
        await using var db = arranged.Builder.CreateContext();
        var sheet = RecalculationSkips.AuditCorrelation(arranged.Document.DocumentId, sheetDefId, arranged.Document.PeriodKey.Value);
        return await db.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.StructureChange
                 WHERE EntityType = {RecalculationSkips.AuditEntityType} AND Operation = {RecalculationSkips.AuditRecalculatedAfterSubmission}
                   AND CorrelationId = {sheet}
                """)
            .SingleAsync();
    }
}
