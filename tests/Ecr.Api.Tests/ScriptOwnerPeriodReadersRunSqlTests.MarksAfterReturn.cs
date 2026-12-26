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
    /// the rows of the year and gets none, so its return records the rows it left out until then. The number stands in the column of the month: one of the
    /// whole year counts the added row anyway.
    /// </summary>
    [Theory(Skip = "TEMP")]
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
            world, world.Doc.TableDefId, await ColumnIdAsync(world, Code("X", month)), "Z",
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

    /// <summary>Which columns the script of the open sheet fills.</summary>
    public enum FilledColumns
    {
        /// <summary>One of January.</summary>
        OfTheMonth,

        /// <summary>One without a month: the first month keeps it for the whole year.</summary>
        OfTheYear,

        /// <summary>Both, in one pass over the same rows.</summary>
        Both,

        /// <summary>Both, and the one of January by a <c>visible var</c>, which is no output of the script but may fill a column (D-175).</summary>
        OfTheYearAndAVisibleVarOfTheMonth,

        /// <summary>One without a month, beside an output that fills no column: that one stands in the list of results of January.</summary>
        OfTheYearAndAnOutputWithoutColumn,
    }

    /// <summary>
    /// The read sheet of January is approved with a row of 10 and stays so; a row of 20 is added to the year after it. January neither shows nor
    /// counts the new row (<c>LateRowRule</c>), so a number of January on another, open sheet does not count it either. The page of the year does
    /// show it, and a number of the year is calculated only with January: it counts the rows of the whole year.
    /// </summary>
    /// <remarks>
    /// Mutations: one list of rows for all outputs - the first two cases or the others are red, whichever list it is; only the
    /// outputs of the script are asked for their columns - the visible var counts the added row; only the columns are asked - the output without one does.
    /// </remarks>
    [Theory(Skip = "TEMP")]
    [InlineData(FilledColumns.OfTheMonth)]
    [InlineData(FilledColumns.OfTheYear)]
    [InlineData(FilledColumns.Both)]
    [InlineData(FilledColumns.OfTheYearAndAVisibleVarOfTheMonth)]
    [InlineData(FilledColumns.OfTheYearAndAnOutputWithoutColumn)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task An_open_sheet_counts_a_row_added_after_the_approval_of_the_sheet_it_reads_only_in_a_number_of_the_year(FilledColumns filled)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        var (ofMonth, ofYear) = (filled != FilledColumns.OfTheYear, filled != FilledColumns.OfTheMonth);
        var visible = filled == FilledColumns.OfTheYearAndAVisibleVarOfTheMonth;
        var withoutColumn = filled == FilledColumns.OfTheYearAndAnOutputWithoutColumn;
        var yearFirst = visible || withoutColumn;
        var text = $"rows from {world.TableCode};\ntable Src = {read.Code};"
                   + (ofMonth ? $"\n{(visible ? "visible var" : "output")} M: kg = Sum(Src.V) * 2;" : string.Empty)
                   + (ofYear ? "\noutput Z: kg = Sum(Src.V) * 3;" : string.Empty);
        var methodologyId = await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, ofMonth && !yearFirst ? Code("X", 1) : "ZRES"), ofMonth && !yearFirst ? "M" : "Z", text);
        if (filled == FilledColumns.Both)
        {
            await AddOutputAsync(world, methodologyId, "Z", await ColumnIdAsync(world, "ZRES"));
        }
        else if (withoutColumn)
        {
            await AddOutputAsync(world, methodologyId, "M", columnId: null);
        }
        else if (visible)
        {
            await BindAsync(world, methodologyId, "M", await ColumnIdAsync(world, Code("X", 1)));
        }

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

        var wanted = (ofMonth ? "M|20 " : string.Empty) + (ofYear ? "Z|90 " : string.Empty);
        var found = (ofMonth ? await ReaderValueAsync(world, 1, "M") + " " : string.Empty) + (ofYear ? await ReaderValueAsync(world, 1) + " " : string.Empty);
        Assert.True(
            found == wanted,
            $"The read sheet is approved for January with a row of 10, a row of 20 was added later. M (twice the sum) is of January, Z (three times the "
            + $"sum) of the year: {found}instead of {wanted}({filled}).");
    }

    /// <summary>One more output of the script, bound to a column of the table that the script goes through, or to none.</summary>
    private static async Task AddOutputAsync(World world, int methodologyId, string output, int? columnId)
    {
        await using var db = world.Builder.CreateContext();
        var version = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.MethodologyId == methodologyId);
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var row = new Ecr.Domain.Entities.Calculations.MethodologyOutput(version.Id, EcrCode.Create(output), unitId, 2);
        row.SetPerSubstance(false);
        db.MethodologyOutputs.Add(row);
        await db.SaveChangesAsync();
        if (columnId is { } column)
        {
            await BindAsync(world, methodologyId, output, column);
        }
    }

    private static async Task BindAsync(World world, int methodologyId, string output, int columnId)
    {
        await using var db = world.Builder.CreateContext();
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(world.Doc.TableDefId, columnId, methodologyId, output, "{}"));
        await db.SaveChangesAsync();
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
