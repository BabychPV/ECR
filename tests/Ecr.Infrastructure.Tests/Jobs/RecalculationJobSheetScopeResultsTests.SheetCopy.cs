// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobSheetScopeResultsTests.SheetCopy.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A methodology calculates the tables of the original sheet; a copy has only its template formulas.</summary>
public sealed partial class RecalculationJobSheetScopeResultsTests
{
    /// <summary>
    /// Only the copy is approved. The next calculation still changes the results of the original, and no result belongs to the copy: this is
    /// why its approval neither locks the inputs of a methodology nor changes what the nightly check advises.
    /// </summary>
    /// <remarks>Mutation proof: drop <c>OriginalOnly()</c> from the plan of the bindings in <c>RecalculationJob</c> - the copy gets results, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task An_approved_copy_has_no_results_of_a_methodology()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false, sharedMethodology: true, periodKey: NonePeriod);
        var ofCopy = await ApprovedCopyWithTableAsync(arranged);

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m, stampTables: true);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, stampTables: true);

        await using var db = arranged.Builder.CreateContext();
        var results = await (
                from result in db.CalculationResults
                join run in db.CalculationRuns on result.CalculationRunId equals run.Id
                where run.Status == CalculationRun.CurrentStatus && result.DocumentId == arranged.Document.DocumentId
                select new { result.TableInstanceId, result.Value })
            .ToListAsync();
        Assert.Contains(results, r => r.TableInstanceId == arranged.Document.TableInstanceId);
        Assert.All(results, r => Assert.Equal(2_001m, r.Value));
        Assert.DoesNotContain(results, r => r.TableInstanceId == ofCopy);
    }

    /// <summary>A copy of the first sheet with its own table in the month, approved; the original stays open.</summary>
    private async Task<long> ApprovedCopyWithTableAsync(Arranged arranged)
    {
        var document = arranged.Document;
        var ofCopy = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        await using var db = arranged.Builder.CreateContext();
        var original = await db.DocumentSheets
            .SingleOrDefaultAsync(s => s.DocumentId == document.DocumentId && s.SheetDefId == document.SheetDefId && s.CopyOfId == null);
        if (original is null)
        {
            original = new DocumentSheet(document.DocumentId, document.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
        }

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        db.TableInstances.Add(new TableInstance(document.PeriodKey, ofCopy, document.DocumentId, document.TableDefId, Now, copy.Id));
        var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value, copy.Id);
        state.Submit(userId: 5, Now);
        state.Approve(userId: 6, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        return ofCopy;
    }
}
