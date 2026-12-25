// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncAnnualTests.ApprovedReads.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The sync adds a row of an event to a year sheet with an approved month: the month neither shows nor counts the row.</summary>
public sealed partial class SourceEventSyncAnnualTests
{
    /// <summary>
    /// March is approved, and its methodology reads the volume of the events. An event of July gets a row with a volume, both recorded in the
    /// first month of the year: March is as it was approved.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-month-late-row")]
    public async Task A_row_of_a_new_event_does_not_call_the_approved_month_out_of_date()
    {
        const int march = 202603;
        await using var stand = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var version = await db.SheetDefs.Where(s => s.Id == stand.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        var layouts = stand.Provider.GetRequiredService<ITemplateLayoutRegistry>();
        try
        {
            await SetLayoutAsync(version, TemplateLayout.YearWithMonthColumns);
            await layouts.RefreshAsync(CancellationToken.None);
            await AddInstanceAsync(stand, march);
            var source = new FakeEventSource(Ev("FEB", Feb, 1m));
            await RunAsync(stand, source, layouts: layouts);
            await AddCalculatedReaderAsync(stand, march);
            await MoveResultToItsOwnColumnAsync(stand);
            var approvedAt = (await db.Database
                    .SqlQuery<DateTime>($"SELECT MAX(ChangedAt) AS Value FROM aud.RowChange WHERE DocumentId = {stand.DocumentId}")
                    .ToListAsync())
                .Single();
            await ApproveWithRowsAsync(stand, march, approvedAt);
            Assert.Empty(await ApprovedMarksAsync(stand));

            source.Result = new SourceEventResult([Ev("FEB", Feb, 1m), Ev("JUL", Jul, 4m)], false, null);
            await RunAsync(stand, source, layouts: layouts);

            Assert.Contains("EF-JUL", await RowKeysAsync(stand));
            Assert.Equal(4m, await VolumeAsync(stand, "EF-JUL"));
            Assert.Equal(
                [202601],
                await db.Database
                    .SqlQuery<int>($"SELECT PeriodKey AS Value FROM aud.RowChange WHERE DocumentId = {stand.DocumentId} AND Action = 1 AND ChangedAt > {approvedAt}")
                    .ToListAsync());
            Assert.Empty(await ApprovedMarksAsync(stand));
        }
        finally
        {
            await SetLayoutAsync(version, TemplateLayout.PerMonthCopies);
        }
    }

    /// <summary>The methodology only reads the volume: its result goes to another column, and the sync writes the volume.</summary>
    private async Task MoveResultToItsOwnColumnAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var result = new ColumnDef(stand.TableDefId, EcrCode.Create("RESULT"), Name("Result"), 90, CellDataType.Calculated);
        db.ColumnDefs.Add(result);
        await db.SaveChangesAsync();
        await db.CalculationBindings.Where(b => b.TableDefId == stand.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(b => b.ColumnDefId, result.Id));
    }

    private async Task<List<int>> ApprovedMarksAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var marked = await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(stand.DocumentId, CancellationToken.None);
        return [.. marked.Select(m => m.PeriodKey)];
    }

    /// <summary>Approves the month as the handler does: with the newest row id of the moment.</summary>
    private async Task ApproveWithRowsAsync(Stand stand, int periodKey, DateTime at)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var userId = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var content = await new ApprovedContentStore(db).CaptureAsync(stand.SheetDefId, CancellationToken.None);
        var state = new ApprovalState(stand.DocumentId, stand.SheetDefId, periodKey);
        state.Submit(userId, at);
        state.Approve(userId, at);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }
}
