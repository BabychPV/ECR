// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.NumbersKept.cs
using Ecr.Application.Calculations;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-approved-month-later-input: a changed number is recorded whatever marks there are, and its record counts however many come after it.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>More records of other numbers follow than any window of the journal holds.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task Many_later_records_of_other_numbers_do_not_hide_a_changed_one(bool backAgain)
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        await using (var press = await ChangeAsync(world, Change.NewVersion))
        {
            await press.RunAsync(world, periodKey: Period(2));
        }

        await RecordOtherNumbersAsync(world, month: 4, ApprovedReadsMark.WindowRows + 100, minutes: 11);
        if (backAgain)
        {
            await WithdrawNewVersionAsync(world);
            await using var back = new Harness(sql.ConnectionString, Now.AddMinutes(20));
            await back.RefreshRegistryAsync();
            await back.RunAsync(world, periodKey: Period(2));
        }

        Assert.Equal(backAgain ? [] : [Period(3)], await MarkedAsync(world));
    }

    /// <summary>
    /// March was marked and then approved with the mark. The next change of February finds the old mark and must be recorded all the same: the
    /// old one goes with the next run of March, which another sheet may ask for.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task A_change_is_recorded_for_an_approved_month_that_has_an_older_mark()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        await using (var press = await ChangeAsync(world, Change.NewVersion))
        {
            await press.RunAsync(world, periodKey: Period(2));
        }

        Assert.Contains(Period(3), await StaleMonthsAsync(world));
        await ApproveAsync(world, 3, Now.AddMinutes(15));
        Assert.Empty(await MarkedAsync(world));

        // Not in the journal: only the run knows that the number is another one.
        await SetInputAsync(world, month: 2, 50m);
        await using var again = new Harness(sql.ConnectionString, Now.AddMinutes(20));
        await again.RefreshRegistryAsync();
        await again.RunAsync(world, periodKey: Period(2));

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>One run changes a number that another month reads and one that no month reads: only the first is recorded.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task Only_a_number_that_is_read_elsewhere_is_recorded()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await using (var db = world.Builder.CreateContext())
        {
            var unread = new ColumnDef(world.Doc.TableDefId, EcrCode.Create(Code("W", 2)), Name("W"), 100, CellDataType.Calculated);
            unread.SetMonth(true, 2);
            db.ColumnDefs.Add(unread);
            await db.SaveChangesAsync();
        }

        await PublishRecordedAsync(world, "W02", Code("W", 2), "row.IN[2]", " * 3", library: false);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);

        await SetInputAsync(world, month: 2, 50m);
        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));

        Assert.Equal("W02|150", await ReaderValueAsync(world, 2, "W02"));
        Assert.Equal(1, await NumbersRecordedAsync(world));
        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>
    /// The year is calculated: February gets another number, and March reads it in the same calculation, which started before it wrote that down. An input
    /// is typed, March is approved with the confirmation of old numbers, and the input is put back: March holds what it would hold today.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ConfirmedOldNumbers)]
    public async Task A_number_changed_by_the_confirmed_calculation_itself_marks_nothing()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        var started = await CalculateYearWithNewNumberAsync(world);
        Assert.Equal("Z|60", await ReaderValueAsync(world, 3));
        Assert.Equal(started, await StartOfNumbersAsync(world, 3));

        await JournalAsync(world, month: 2, "30", "50", minutes: 15);
        await ApproveWithOldNumbersAsync(world, 3, Now.AddMinutes(20), started);
        Assert.Equal([Period(3)], await MarkedAsync(world));
        await JournalAsync(world, month: 2, "50", "30", minutes: 25);
        Assert.Empty(await MarkedAsync(world));

        // A later calculation that changes the number marks March, and the one that brings it back takes the mark away.
        await CalculateFebruaryAsync(50m, minutes: 30);
        Assert.Equal([Period(3)], await MarkedAsync(world));
        await CalculateFebruaryAsync(30m, minutes: 40);
        Assert.Empty(await MarkedAsync(world));

        async Task CalculateFebruaryAsync(decimal input, int minutes)
        {
            await SetInputAsync(world, month: 2, input);
            await RunMonthAsync(world, 2, minutes);
        }
    }

    /// <summary>In the same calculation of the year January came before February and still holds the old number: that is a change for it.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ConfirmedOldNumbers)]
    public async Task A_number_changed_later_in_the_confirmed_calculation_marks_the_month_before()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        var started = await CalculateYearWithNewNumberAsync(world);
        Assert.Equal("Z|20", await ReaderValueAsync(world, 1));
        Assert.Equal(started, await StartOfNumbersAsync(world, 1));

        await ApproveWithOldNumbersAsync(world, 1, Now.AddMinutes(20), started);

        Assert.Equal([Period(1)], await MarkedAsync(world));
    }

    private const string ConfirmedOldNumbers = "fx-approve-outdated-mark-stays";

    /// <summary>
    /// The input of February changes past the journal and the year is calculated in one go, without the queued pass of January. Another sheet is
    /// approved: in a year without an approval no numbers are written down.
    /// </summary>
    /// <returns>The start of that calculation, before the record of the changed number.</returns>
    private async Task<DateTime> CalculateYearWithNewNumberAsync(World world)
    {
        await CalculateYearAsync(world);
        await ApproveOtherAsync(world, await AddSheetAsync(world), month: 1);
        await SetInputAsync(world, month: 2, 30m);
        await using var year = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await year.RefreshRegistryAsync();
        await year.RunAsync(world, periodKey: null);
        Assert.NotEqual(0, await NumbersRecordedAsync(world));
        return await StartOfNumbersAsync(world, 2);
    }

    /// <summary>When the calculation started that the present numbers of a month come from.</summary>
    private static async Task<DateTime> StartOfNumbersAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var started = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == world.Doc.DocumentId && r.PeriodKey == Period(month) && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.StartedAt)
            .SingleAsync();
        return DateTime.SpecifyKind(started, DateTimeKind.Utc);
    }

    /// <summary>An approval with the confirmation that the numbers are old; <paramref name="calculatedAt"/>: <c>null</c> - never calculated.</summary>
    private static async Task ApproveWithOldNumbersAsync(World world, int month, DateTime at, DateTime? calculatedAt)
    {
        await ApproveAsync(world, month, at);
        await using var db = world.Builder.CreateContext();
        var facts = new OutOfDateFacts(
            "hash", calculatedAt is null ? OutOfDateFacts.NeverCalculated : OutOfDateFacts.Changed, calculatedAt, [], [], [], HiddenSheets: 0);
        db.ApprovalEvents.Add(new ApprovalEvent(
            world.Doc.DocumentId, world.Doc.SheetDefId, Period(month), DocumentStatus.Submitted, DocumentStatus.Approved, ApprovalAction.Approve,
            byUserId: 6, at, OutOfDateRecord.Write(facts)));
        await db.SaveChangesAsync();
    }

    /// <summary>Records of a month that nobody reads, each with another number.</summary>
    private static async Task RecordOtherNumbersAsync(World world, int month, int count, int minutes)
    {
        await using var db = world.Builder.CreateContext();
        var columnId = (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == world.Doc.TableDefId).ToListAsync())
            .Single(c => c.Code == Code("X", month)).Id;
        var written = await db.Database.ExecuteSqlAsync(
            $"""
             INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, OldJson, NewJson,
                                         ChangedByUserId, CorrelationId)
             SELECT TOP ({count}) {Now.AddMinutes(minutes)}, {world.Doc.TemplateVersionId}, {RecalculationSkips.AuditEntityType}, {columnId}, 0,
                    {MonthNumbers.Operation}, CONCAT(N'a', x.N), CONCAT(N'b', x.N), 0,
                    CONCAT({MonthNumbers.Head(world.Doc.DocumentId)}, {Period(month)}, N':', {columnId})
               FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS x
             """);
        Assert.Equal(count, written);
    }
}
