// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncAnnualTests.ApprovedReads.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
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

    /// <summary>
    /// February is approved on a sheet that adds up the volumes of the event table; the sheet with the events is open. The event leaves the source
    /// and comes back under its id without a volume: the sum of February would be 4 instead of 14 today, and only the records of the row say so, because
    /// the sync deletes the row together with its cells. With the volume it had the month is marked too: nothing recorded what was deleted, and
    /// one mark too many is better than a change nobody sees.
    /// </summary>
    /// <param name="volume">The volume the event comes back with; <c>null</c> - none.</param>
    /// <param name="byResult">
    /// The approved sheet takes the result of a methodology of the event table that reads the volume alone. A script that names the event table
    /// counts as a reader of all its columns, and the start of the event is written again in any case.
    /// </param>
    [Theory]
    [InlineData(null, false)]
    [InlineData(10, false)]
    [InlineData(null, true)]
    [InlineData(10, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-month-late-row")]
    public async Task An_event_that_goes_and_comes_back_marks_the_approved_month_that_adds_up_its_volume(int? volume, bool byResult)
    {
        const int february = 202602;
        await using var stand = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var version = await db.SheetDefs.Where(s => s.Id == stand.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        var layouts = stand.Provider.GetRequiredService<ITemplateLayoutRegistry>();
        try
        {
            await SetLayoutAsync(version, TemplateLayout.YearWithMonthColumns);
            await layouts.RefreshAsync(CancellationToken.None);

            // The event of July stays all the time: an answer without any event is taken for a failure of the source and deletes nothing.
            var source = new FakeEventSource(Ev("FEB", Feb, 10m), Ev("JUL", Jul, 4m));
            await RunAsync(stand, source, layouts: layouts);
            Assert.Equal(["EF-FEB", "EF-JUL"], await RowKeysAsync(stand));
            if (byResult)
            {
                await AddCalculatedReaderAsync(stand, february);
                await MoveResultToItsOwnColumnAsync(stand);
            }

            var readerSheet = await AddSheetThatReadsTheEventsAsync(stand, version, february, byResult);
            var approvedAt = (await db.Database
                    .SqlQuery<DateTime>($"SELECT MAX(ChangedAt) AS Value FROM aud.RowChange WHERE DocumentId = {stand.DocumentId}")
                    .ToListAsync())
                .Single();
            await ApproveWithRowsAsync(stand with { SheetDefId = readerSheet }, february, approvedAt);
            Assert.Empty(await ApprovedMarksAsync(stand));

            // The row is written with the time of the server and deleted with the clock of the job: the deletion comes right after the approval.
            source.Result = new SourceEventResult([Ev("JUL", Jul, 4m)], false, null);
            await RunAsync(stand, source, to: Now, at: approvedAt.AddMilliseconds(1), layouts: layouts);
            Assert.Equal(["EF-JUL"], await RowKeysAsync(stand));
            Assert.Equal([february], await ApprovedMarksAsync(stand));

            // It is over, as before, and only its volume is missing: an event without an end gets no row.
            var back = volume is { } v ? Ev("FEB", Feb, v) : Ev("FEB", Feb, 10m) with { Attributes = [] };
            source.Result = new SourceEventResult([back, Ev("JUL", Jul, 4m)], false, null);
            await RunAsync(stand, source, to: Now, at: approvedAt.AddMilliseconds(2), layouts: layouts);
            Assert.Equal(["EF-FEB", "EF-JUL"], await RowKeysAsync(stand));
            Assert.Equal((decimal?)volume, await VolumeAsync(stand, "EF-FEB"));

            var marked = await ApprovedMarksAsync(stand);
            Assert.True(
                marked is [february],
                "The event is back with the volume " + (volume?.ToString(CultureInfo.InvariantCulture) ?? "(empty)")
                + (byResult ? ", the approved sheet takes the result made of the volumes" : ", the approved sheet reads the event table")
                + ", February was approved with 14. Months marked as out of date: "
                + (marked.Count == 0 ? "none, so nobody learns that the sum would be another one" : string.Join(", ", marked)));
        }
        finally
        {
            await SetLayoutAsync(version, TemplateLayout.PerMonthCopies);
        }
    }

    /// <summary>
    /// A second sheet of the version, with a table in the month whose script reads the table of the events or, <paramref name="byResult"/>, takes the
    /// result of the methodology that fills a column there.
    /// </summary>
    private async Task<int> AddSheetThatReadsTheEventsAsync(Stand stand, int templateVersionId, int periodKey, bool byResult)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();
        var events = await db.TableDefs.Where(t => t.Id == stand.TableDefId).Select(t => t.Code).SingleAsync();
        var sheet = new SheetDef(templateVersionId, EcrCode.Create("SUM" + tag), Name("Sums"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("SUMT" + tag), Name("Sums"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var result = new ColumnDef(table.Id, EcrCode.Create("SUM"), Name("Sum"), 1, CellDataType.Calculated);
        db.ColumnDefs.Add(result);
        var methodology = new Methodology(EcrCode.Create("SUMM" + tag), Name("Sum of the events"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var published = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        published.Publish(2, "sum of the events", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(published);
        db.CalculationBindings.Add(new CalculationBinding(table.Id, result.Id, methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync();
        if (byResult)
        {
            var source = await db.CalculationBindings.Where(b => b.TableDefId == stand.TableDefId).Select(b => b.MethodologyId).SingleAsync();
            db.MethodologyDependencies.Add(new MethodologyDependency(methodology.Id, source));
        }
        else
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(published.Id, events));
        }

        await db.SaveChangesAsync();
        await AddInstanceAsync(stand with { TableDefId = table.Id }, periodKey);
        return sheet.Id;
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
