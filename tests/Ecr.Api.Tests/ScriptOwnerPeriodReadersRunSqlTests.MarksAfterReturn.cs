using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A year sheet is approved, a row is added to the year, and an approved sheet reads the table with the row. The approved number is the one a
/// calculation gives today, or the month is marked.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>What happens around the row that was added after the read sheet was approved.</summary>
    public enum LateRowStory
    {
        /// <summary>The reader is approved after the row was added, then the read sheet is returned to work: the row is a row of the month again.</summary>
        ReadSheetReturned,

        /// <summary>The reader was approved before the row was added; the read sheet stays approved.</summary>
        ReaderApprovedBefore,
    }

    /// <summary>
    /// February is the control of the return: it has no row of its own until the return adds one, and that is recorded. The first month holds
    /// the rows of the year and gets none, so its return records the rows it left out until then.
    /// </summary>
    [Theory]
    [InlineData(1, LateRowStory.ReadSheetReturned)]
    [InlineData(2, LateRowStory.ReadSheetReturned)]
    [InlineData(1, LateRowStory.ReaderApprovedBefore)]
    [InlineData(2, LateRowStory.ReaderApprovedBefore)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task An_approved_number_over_a_late_row_is_the_one_of_today_or_marked(int month, LateRowStory story)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {read.Code};\noutput Z: kg = Sum(Src.V) * 2;");
        await SetCellAsync(world, read, month: 1, row: 0, "V", 10m);
        await RunMonthAsync(world, month, minutes: 0);
        Assert.Equal("Z|20", await ReaderValueAsync(world, month));
        await ApproveWithMarkAsync(world, read.SheetDefId, month);
        if (story == LateRowStory.ReaderApprovedBefore)
        {
            await ApproveWithMarkAsync(world, world.Doc.SheetDefId, month);
        }

        await AddLateRowAsync(world, read, 20m);
        // A month whose sheets are all approved is not calculated.
        if (story == LateRowStory.ReadSheetReturned)
        {
            await RunMonthAsync(world, month, minutes: 2);
            await ApproveWithMarkAsync(world, world.Doc.SheetDefId, month, Now.AddMinutes(5));
        }

        var approved = await ReaderValueAsync(world, month);
        if (story == LateRowStory.ReadSheetReturned)
        {
            await ReturnSheetAsync(world, read.SheetDefId, month, minutes: 6);
            await RunMonthAsync(world, month, minutes: 10);
            Assert.Equal(approved, await ReaderValueAsync(world, month));
        }

        var marked = await MarkedAsync(world);

        // What the number would be: the reader is returned too and calculated.
        await ReturnSheetAsync(world, world.Doc.SheetDefId, month, minutes: 20);
        await RunMonthAsync(world, month, minutes: 25);
        var today = await ReaderValueAsync(world, month);

        output.WriteLine($"month {month}, {story}: approved with {approved}, today {today}, marked [{string.Join(", ", marked)}]");
        Assert.True(
            approved == today || marked.Contains(Period(month)),
            $"Month {month} of the reader is approved with {approved}, a calculation gives {today} today, and nothing says so ({story}).");
    }

    /// <summary>
    /// The read sheet of January is approved and stays so; a row is added to the year after it. January neither shows nor counts the row
    /// (<c>LateRowRule</c>), so another sheet of January that is still open does not count it either.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task An_open_sheet_does_not_count_a_row_that_the_approved_sheet_it_reads_does_not_have()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {read.Code};\noutput Z: kg = Sum(Src.V) * 2;");
        await SetCellAsync(world, read, month: 1, row: 0, "V", 10m);
        await ApproveWithMarkAsync(world, read.SheetDefId, 1);
        var late = await AddLateRowAsync(world, read, 20m);
        await using (var db = world.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.AsNoTracking()
                .SingleAsync(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == read.SheetDefId);
            Assert.True(late > state.ApprovedRowMark, $"row {late}, mark {state.ApprovedRowMark}");
        }

        await RunMonthAsync(world, 1, minutes: 2);

        var value = await ReaderValueAsync(world, 1);
        Assert.True(
            value == "Z|20",
            $"January of the read sheet is approved with one row of 10; a row of 20 was added later and is not part of it. The open sheet that sums "
            + $"January shows {value} instead of Z|20.");
    }

    // ── steps ────────────────────────────────────────────────────────────

    /// <summary>A row that somebody adds while March is open: one in the first month, one in March, both in the journal, and its common value.</summary>
    private static async Task<long> AddLateRowAsync(World world, AddedTable table, decimal value)
    {
        var (first, mirror) = (await NewRowIdAsync(world), await NewRowIdAsync(world));
        await using var db = world.Builder.CreateContext();
        foreach (var (month, id) in new[] { (1, first), (3, mirror) })
        {
            var period = Period(month);
            var instance = await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == world.Doc.DocumentId && i.TableDefId == table.TableDefId && i.PeriodKeyValue == period)
                .Select(i => i.Id)
                .SingleAsync();
            db.TableRows.Add(new TableRow(Key(month), id, instance, RowKey.Create("LATE"), 100, Now.AddMinutes(1)));
            await db.SaveChangesAsync();
            await new RowChangeAudit(db).WriteRowChangesAsync(
                [new RowChangeRecord(
                    Now.AddMinutes(1), world.Doc.DocumentId, period, instance, table.TableDefId, id, "LATE", RowChangeAction.Added, 7,
                    CellChangeOrigins.UserEdit, CorrelationId: null)],
                CancellationToken.None);
        }

        var added = table with { Rows = new Dictionary<int, long[]> { [1] = [first] } };
        await SetCellAsync(world, added, month: 1, row: 0, "V", value);
        await JournalOfAsync(
            world, added, month: 1, row: 0, "V", before: null, value.ToString(System.Globalization.CultureInfo.InvariantCulture), minutes: 1);
        return first;
    }

    private async Task ReturnSheetAsync(World world, int sheetDefId, int month, int minutes)
    {
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes));
        await harness.RefreshRegistryAsync();
        await harness.ReturnAsync(world, sheetDefId, month, Now.AddMinutes(minutes));
    }
}
