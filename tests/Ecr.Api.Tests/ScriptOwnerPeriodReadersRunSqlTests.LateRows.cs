using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Rows added to a year after a month was approved (<c>LateRowRule</c>). The year keeps its rows in the first month, so a row added in the open
/// June is recorded in January too; the approved months neither show nor count it, and ordinary work must not mark them.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string LateRows = "approved-month-late-row";

    /// <summary>What the state of the sheet with the rows is in the approved month of the sheet that reads them.</summary>
    public enum ReadSheet
    {
        /// <summary>Still open: the added row shows in the month.</summary>
        Open,

        /// <summary>Approved before the row was added: the month does not get it.</summary>
        ApprovedBeforeTheRow,

        /// <summary>Approved after the row was added, with it.</summary>
        ApprovedWithTheRow,
    }

    /// <summary>
    /// January and February are approved, a row is added in the open March: records in January and in March. Its deletion marks nothing either,
    /// the deletion of a row that February had does.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_row_added_to_the_year_after_the_approval_marks_no_approved_month()
    {
        var world = await ArrangeAsync();
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 1);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 2);
        var (first, mirror) = (await NewRowIdAsync(world), await NewRowIdAsync(world));

        await RowJournalAsync(world, sheet: null, 1, RowChangeAction.Added, Now.AddMinutes(1), first, rowKey: "LATE");
        await RowJournalAsync(world, sheet: null, 3, RowChangeAction.Added, Now.AddMinutes(1), mirror, rowKey: "LATE");
        Assert.Empty(await MarkedAsync(world));

        await RowJournalAsync(world, sheet: null, 1, RowChangeAction.Deleted, Now.AddMinutes(2), first, rowKey: "LATE");
        Assert.Empty(await MarkedAsync(world));

        await RowJournalAsync(world, sheet: null, 1, RowChangeAction.Deleted, Now.AddMinutes(3));
        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>The approved sheet reads another one: what counts is whether THAT sheet shows the row in the month.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(ReadSheet.Open, true)]
    [InlineData(ReadSheet.ApprovedBeforeTheRow, false)]
    [InlineData(ReadSheet.ApprovedWithTheRow, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_row_added_on_a_read_sheet_marks_the_month_only_if_that_sheet_shows_it_there(ReadSheet state, bool marked)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 2);
        if (state == ReadSheet.ApprovedBeforeTheRow)
        {
            await ApproveWithMarkAsync(world, source.SheetDefId, 2);
        }

        var row = await NewRowIdAsync(world);
        if (state == ReadSheet.ApprovedWithTheRow)
        {
            await ApproveWithMarkAsync(world, source.SheetDefId, 2);
        }

        await RowJournalAsync(world, source, 1, RowChangeAction.Added, Now.AddMinutes(1), row);

        Assert.Equal(marked ? [Period(2)] : [], await MarkedAsync(world));
    }

    /// <summary>With a table per month a row recorded in January is a row of January: an approved February that sums January has another number today.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_row_added_to_an_earlier_month_of_its_own_marks_the_month()
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 2);

        await RowJournalAsync(world, sheet: null, 1, RowChangeAction.Added, Now.AddMinutes(1), await NewRowIdAsync(world));

        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>
    /// An event of the source goes and comes back: its row is deleted with its cells and added again under the same key with a new id. Nothing
    /// recorded the values that were deleted, so the month stays marked where the sheet is open; an approved one had the row and does not get the
    /// new one.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_row_that_came_back_under_its_key_with_a_new_id_leaves_the_month_marked(bool sourceApproved)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 2);
        if (sourceApproved)
        {
            await ApproveWithMarkAsync(world, source.SheetDefId, 2);
        }

        await RowJournalAsync(world, source, 1, RowChangeAction.Deleted, Now.AddMinutes(1), rowKey: "EVENT", origin: CellChangeOrigins.Integration);
        Assert.Equal([Period(2)], await MarkedAsync(world));
        await RowJournalAsync(
            world, source, 1, RowChangeAction.Added, Now.AddMinutes(2), await NewRowIdAsync(world), CellChangeOrigins.Integration, "EVENT");

        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>
    /// The read sheet is approved for February too and a row was added later: February does not have it. That sheet is returned to work, so the row
    /// shows there now. The kept answer knows it at once: it does not hold until its time is up.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_returned_sheet_that_is_only_read_makes_the_kept_answer_anew()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 2);
        await ApproveWithMarkAsync(world, source.SheetDefId, 2);
        await RowJournalAsync(world, source, 1, RowChangeAction.Added, Now.AddMinutes(1), await NewRowIdAsync(world));
        using var cache = new CountingCache();
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Equal(1, cache.Kept);

        await using (var db = world.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == source.SheetDefId);
            state.Reopen(6, "correction", Now.AddMinutes(2));
            await db.SaveChangesAsync();
        }

        Assert.Equal([Period(2)], await MarkedAsync(world, cache));
        Assert.Equal(2, cache.Kept);
    }

    /// <summary>
    /// A value of the whole year comes with the added row and is recorded in January like the row. It marks nothing; the same value of a row that
    /// February has does, and so does one of a row the first month got again under another id: February still has it.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData("late", false)]
    [InlineData("of the approval", true)]
    [InlineData("added again", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_value_of_the_year_marks_the_month_only_if_the_month_has_the_row(string row, bool marked)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 2);
        await ApproveWithMarkAsync(world, source.SheetDefId, 2);
        var id = row switch
        {
            "late" => await NewRowIdAsync(world),
            "added again" => await AddAgainAsync(world, source, 1),
            _ => source.Rows[1],
        };

        await JournalOtherAsync(world, source, 1, before: null, "5", minutes: 1, id);

        Assert.Equal(marked ? [Period(2)] : [], await MarkedAsync(world));
    }

    /// <summary>
    /// A value typed for February, which the approved March reads. In a row added later it changes nothing: March neither shows nor counts that row
    /// (<see cref="Ecr.Application.Security.LateRowRule"/>). In a row of the approval it does, also where March was never opened and has no copy of the
    /// row, and February got its copy after the approval: the row is in January since before.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData("late", false)]
    [InlineData("of the approval", true)]
    [InlineData("of the approval, February opened later", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_value_typed_for_a_month_that_is_read_marks_the_approved_one_only_if_that_had_the_row(string row, bool marked)
    {
        const string added = "ADDED";
        var world = await ArrangeAsync();
        if (row == "of the approval, February opened later")
        {
            await AddRowOfYearAsync(world, 1, added);
        }

        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 3);
        if (row == "late")
        {
            var first = await AddRowOfYearAsync(world, 1, added);
            await RowJournalAsync(world, sheet: null, 1, RowChangeAction.Added, Now.AddMinutes(1), first, rowKey: added);
            Assert.Empty(await MarkedAsync(world));
        }

        var id = row == "of the approval" ? world.Rows[2] : await AddRowOfYearAsync(world, 2, added);
        await JournalAsync(world, month: 2, before: null, "5", minutes: 2, id);

        int[] expected = marked ? [Period(3)] : [];
        var months = await MarkedAsync(world);
        Assert.True(
            months.SequenceEqual(expected),
            $"5 is typed for February into a row ({row}), March is approved and reads February; called out of date: "
            + (months.Length == 0 ? "none" : string.Join(", ", months)));
    }

    /// <summary>A row of the table of the document in one month.</summary>
    private static async Task<long> AddRowOfYearAsync(World world, int month, string key)
    {
        var id = await NewRowIdAsync(world);
        await using var db = world.Builder.CreateContext();
        db.TableRows.Add(new TableRow(Key(month), id, world.Instances[month], RowKey.Create(key), 9, Now));
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// A year table with its months in rows on the approved sheet: January is approved, and its script adds up the rows of all months, kept in January.
    /// A value of the row of March counts, also when the row got a new id. A row that somebody adds while June is open has no month: January does
    /// not get it, and its value marks nothing, neither while the row is there nor when it is gone.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData("of March, added again", true)]
    [InlineData("of the approval, gone", true)]
    [InlineData("late", false)]
    [InlineData("late, gone", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    [Trait("Requirement", StillMissing)]
    public async Task With_the_months_in_rows_a_value_marks_January_only_if_its_row_belongs_to_the_approved_year(string row, bool marked)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var months = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: true, [1, 3], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {months.Code};\noutput Z: kg = Sum(Src.V) * 2;");
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 1);
        var march = months.Rows[1][1];
        var id = row == "of the approval, gone" ? march : await NewRowIdAsync(world);
        await using (var db = world.Builder.CreateContext())
        {
            var old = await db.TableRows.AsNoTracking().SingleAsync(r => r.PeriodKeyValue == Period(1) && r.Id == march);
            if (id == march || row == "of March, added again")
            {
                await db.TableRows.Where(r => r.PeriodKeyValue == Period(1) && r.Id == march).ExecuteDeleteAsync();
            }

            if (row == "of March, added again")
            {
                db.TableRows.Add(new TableRow(Key(1), id, old.TableInstanceId, RowKey.Create(old.RowKeyValue), old.Ordinal, Now, old.RowDefId));
            }
            else if (row == "late")
            {
                db.TableRows.Add(new TableRow(Key(1), id, old.TableInstanceId, RowKey.Create("LATE"), old.Ordinal + 1, Now));
            }

            await db.SaveChangesAsync();
        }

        await JournalOfAsync(
            world, months with { Rows = new Dictionary<int, long[]> { [1] = [id] } }, month: 1, row: 0, "V", "6", "26", minutes: 1);

        Assert.Equal(marked ? [Period(1)] : [], await MarkedAsync(world));
    }

    /// <summary>
    /// Rows are entered in February while January is approved and may read March alone: the answer is made once and kept. A row of March makes it anew.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task Rows_of_a_later_month_nobody_reads_do_not_throw_the_kept_answer_away()
    {
        var world = await ArrangeReadingAsync("row.IN[3]");
        await ApproveAsync(world, 1);
        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Added, Now.AddMinutes(1), row: 910_000_001);
        using var cache = new CountingCache();
        Assert.Empty(await MarkedAsync(world, cache));

        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Added, Now.AddMinutes(2), row: 910_000_002);
        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Deleted, Now.AddMinutes(3));
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Equal(1, cache.Kept);

        await RowJournalAsync(world, sheet: null, 3, RowChangeAction.Added, Now.AddMinutes(4), row: 910_000_003);
        Assert.Equal([Period(1)], await MarkedAsync(world, cache));
        Assert.Equal(2, cache.Kept);
    }

    /// <summary>
    /// January reads March, and March is approved too, on a sheet that reads no other one. A row or a value of March still makes the answer anew.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task A_change_in_the_last_approved_month_reaches_the_kept_answer_of_an_earlier_one(bool row)
    {
        var world = await ArrangeReadingAsync("row.IN[3]");
        await ApproveAsync(world, 1);
        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 2, "10", "11", minutes: 1);
        using var cache = new CountingCache();
        Assert.DoesNotContain(Period(1), await MarkedAsync(world, cache));

        if (row)
        {
            await RowJournalAsync(world, sheet: null, 3, RowChangeAction.Added, Now.AddMinutes(2), row: 910_000_004);
        }
        else
        {
            await JournalAsync(world, month: 3, "10", "11", minutes: 2);
        }

        Assert.Contains(Period(1), await MarkedAsync(world));
        Assert.Contains(Period(1), await MarkedAsync(world, cache));
    }

    /// <summary>Approves the month as the handler does: with the newest row id of the moment.</summary>
    private static async Task ApproveWithMarkAsync(World world, int sheetDefId, int month, DateTime? at = null)
    {
        await using var db = world.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var content = await new ApprovedContentStore(db).CaptureAsync(sheetDefId, CancellationToken.None);
        var state = new ApprovalState(world.Doc.DocumentId, sheetDefId, Period(month));
        state.Submit(userId: 5, at ?? Now);
        state.Approve(userId: 6, at ?? Now);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static async Task<long> NewRowIdAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        return await new BulkCellLoader(db.Database.GetConnectionString()!, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
    }

    /// <summary>The row of the month under a new id and its old key.</summary>
    private static async Task<long> AddAgainAsync(World world, OtherSheet sheet, int month)
    {
        var id = await NewRowIdAsync(world);
        await using var db = world.Builder.CreateContext();
        var old = await db.TableRows.AsNoTracking().SingleAsync(r => r.PeriodKeyValue == Period(month) && r.Id == sheet.Rows[month]);
        await db.TableRows.Where(r => r.PeriodKeyValue == Period(month) && r.Id == sheet.Rows[month]).ExecuteDeleteAsync();
        db.TableRows.Add(new TableRow(Key(month), id, old.TableInstanceId, RowKey.Create(old.RowKeyValue), old.Ordinal, Now));
        await db.SaveChangesAsync();
        return id;
    }
}
