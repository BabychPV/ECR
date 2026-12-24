using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A sheet and its copy in one month have an approval each: the change marks the month while one of them is open.</summary>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>One of the two is approved: the month is not approved, it is marked, and the mark stands at the open one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    [Trait("AC", "AC-U")]
    public async Task Month_with_an_open_sheet_beside_an_approved_copy_is_marked(bool copyApproved)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthInstanceAsync(db, chain);
            var original = await db.DocumentSheets
                .SingleOrDefaultAsync(s => s.DocumentId == chain.DocumentId && s.SheetDefId == chain.SheetDefId && s.CopyOfId == null);
            if (original is null)
            {
                original = new DocumentSheet(chain.DocumentId, chain.SheetDefId);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
            }

            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            var ofCopy = -chain.DocumentId - 5_000_000_000L;
            db.TableInstances.Add(new TableInstance(new PeriodKey(YearMonth), ofCopy, chain.DocumentId, chain.TableDefId, Now, copy.Id));
            var state = new ApprovalState(chain.DocumentId, chain.SheetDefId, YearMonth, copyApproved ? copy.Id : null);
            state.Submit(Me, Now);
            state.Approve(Me, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);

            var month = Assert.Single(await new BindingMonthStore(db).ListCalculatedAsync([chain.TableDefId], CancellationToken.None));
            Assert.False(month.Approved, "one of the two sheets is open, the month is listed as approved");
            await MarkAsync(db, chain, Now.AddHours(1));

            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: true);
            var marked = await db.Database.SqlQuery<long>($"""
                SELECT TableInstanceId AS Value FROM aud.RowChange WHERE DocumentId = {chain.DocumentId} AND PeriodKey = {YearMonth} AND [Action] = 3
                """).SingleAsync();
            Assert.Equal(copyApproved, marked != ofCopy);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }
}
