// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedFormulaMonths.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F210: which month a formula belongs to. A total of the year belongs to none, so it marks no approved month (owner, 25.12). Any other number of the
/// year does mark the month whose formula reads it, and a row of a month belongs to its month as a column does.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>
    /// A page per month, and the setting keeps every column of a month once. The total on the page of March adds up all months: an open month typed later
    /// is no reason to call March out of date. A formula that reads the page of the month before still is.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_total_of_the_year_on_the_page_of_a_month_does_not_mark_it()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddNumberAsync(
            world, "TOTAL", month: null, "SUM(" + string.Join(", ", Enumerable.Range(1, 12).Select(m => $"[{Code("IN", m)}]")) + ")",
            [.. Enumerable.Range(1, 12).Select(m => world.InputColumns[m])]);
        await ApproveAsync(world, 3);

        await CellAsync(world, 2, world.InputColumns[2], "5", "7", minutes: 1);
        await CellAsync(world, 6, world.InputColumns[6], null, "7", minutes: 1, world.Rows[1]);
        Assert.Empty(await MarkedWithSettingAsync(world));

        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[2]);
        Assert.Equal([Period(3)], await MarkedWithSettingAsync(world));
    }

    /// <summary>The formula of March reads a calculated number of the year, and that number becomes another one.</summary>
    /// <param name="text">How the number of the year is made.</param>
    /// <param name="months">The months it reads.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData("[IN_M02] * 2", new[] { 2 }, true)]
    [InlineData("5", new int[0], true)]
    [InlineData("[IN_M01] + [IN_M02]", new[] { 1, 2 }, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task Of_the_calculated_numbers_of_the_year_only_a_total_marks_nothing(string text, int[] months, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        var number = await AddNumberAsync(world, "NUMBER", month: null, text, [.. months.Select(m => world.InputColumns[m])]);
        await AddNumberAsync(world, "FREAD", month: 3, "[NUMBER] * 3", [number]);
        await ApproveAsync(world, 3);

        await CellAsync(world, 1, number, "5", "7", minutes: 1);

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// A page per month, and the setting keeps the number of May once. The column of May belongs to May on every page, so typing May says nothing of the
    /// approved March; a column of March, or of no month, that reads May does.
    /// </summary>
    /// <param name="month">The month of the column with the formula; 0 - none.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData(5, false)]
    [InlineData(3, true)]
    [InlineData(0, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_column_of_another_month_on_the_page_of_a_month_does_not_mark_it(int month, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddNumberAsync(world, "TWICE", month == 0 ? null : month, $"[{Code("IN", 5)}] * 2", [world.InputColumns[5]]);
        await ApproveAsync(world, 3);

        await CellAsync(world, 5, world.InputColumns[5], null, "7", minutes: 1, world.Rows[1]);

        Assert.Equal(marked ? [Period(3)] : [], await MarkedWithSettingAsync(world));
    }

    /// <summary>The copy of a sheet in a year layout: its column of May reads May of another sheet and says nothing of the approved March of the copy.</summary>
    /// <param name="month">The month of the column with the formula.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData(5, false)]
    [InlineData(3, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_column_of_another_month_does_not_mark_the_month_of_a_copy(int month, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        var other = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: false, [], "IN_M05");
        await AddNumberAsync(world, "TWICE", month, "1", [other.Columns["IN_M05"]], from: other.TableDefId);
        await ApproveCopyOfMarchAsync(world);

        await CellAsync(world, 5, other.Columns["IN_M05"], "5", "7", minutes: 1, other.Rows[1][0]);

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// The copy of a sheet in a year layout adds up two months of another sheet. Where the months share the table it is a total of the year and says nothing of
    /// the approved March of the copy; where each month has rows of its own it is a number of March.
    /// </summary>
    /// <param name="layout">How the table with the formula holds its months.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData(TableLayoutKind.PerPeriodInstance, false)]
    [InlineData(TableLayoutKind.Static, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F383")]
    public async Task A_copy_that_adds_up_months_is_out_of_date_where_each_month_has_rows_of_its_own(TableLayoutKind layout, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        await using (var db = world.Builder.CreateContext())
        {
            Assert.Equal(1, await db.TableDefs.Where(t => t.Id == world.Doc.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(t => t.LayoutKind, layout)));
        }

        var other = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: false, [], "IN_M04", "IN_M05");
        await AddNumberAsync(world, "ADDSUP", month: null, "[IN_M04] + [IN_M05]", [other.Columns["IN_M04"], other.Columns["IN_M05"]], from: other.TableDefId);
        await ApproveCopyOfMarchAsync(world);

        await CellAsync(world, 5, other.Columns["IN_M05"], "5", "7", minutes: 1, other.Rows[1][0]);

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    private async Task ApproveCopyOfMarchAsync(World world)
    {
        var (copy, _) = await AddSheetCopyAsync(world, 3);
        await using var db = world.Builder.CreateContext();
        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(3), copy);
        state.Submit(userId: 5, Now);
        state.Approve(userId: 6, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The formula of March reads a total of the year over which a person may type. What a calculation writes marks nothing. What a person typed does, and
    /// so does taking away a number that was approved as typed; typed and taken away again it is the total it was.
    /// </summary>
    /// <param name="records">Origin, value before and after; before the bar - what was there before the approval.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData("Recalculation 5 7", false)]
    [InlineData("FormulaOverride 5 7", true)]
    [InlineData("FormulaOverride 5 5", false)]
    [InlineData("FormulaOverride - 5|FormulaOverride 5 5", false)]
    [InlineData("Recalculation 5 6;FormulaOverride 6 7", true)]
    [InlineData("Recalculation 5 6;FormulaOverride 6 5", false)]
    [InlineData("FormulaOverride 5 9;FormulaRestored 9 -", false)]
    [InlineData("FormulaOverride 5 9;FormulaRestored 9 -;Recalculation - 7", false)]
    [InlineData("FormulaRestored 5 -;Recalculation - 7", true)]
    [InlineData("FormulaRestored 5 -;Recalculation - 5", false)]
    [InlineData("FormulaOverride - 5|FormulaOverride 5 9;FormulaRestored 9 -;Recalculation - 7", true)]
    [InlineData("FormulaOverride - 5;Recalculation 5 5|FormulaOverride 5 9;FormulaRestored 9 -;Recalculation - 7", true)]
    [InlineData("FormulaOverride - 5;FormulaRestored 5 -;Recalculation - 5|FormulaOverride 5 9;FormulaRestored 9 -;Recalculation - 7", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_number_typed_over_a_total_marks_the_month_that_reads_it(string records, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        var total = await AddNumberAsync(
            world, "NUMBER", month: null, "[IN_M01] + [IN_M02]", [world.InputColumns[1], world.InputColumns[2]], manual: true);
        await AddNumberAsync(world, "FREAD", month: 3, "[NUMBER] * 3", [total]);
        await ApproveAsync(world, 3);

        var parts = records.Split('|');
        for (var i = 0; i < parts.Length; i++)
        {
            await RecordsAsync(world, month: 1, total, parts[i], i == parts.Length - 1 ? 1 : -60);
        }

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// A calculation writes more records after it than the reading looks at: the typed number is found all the same, and the calculation alone marks nothing.
    /// </summary>
    /// <param name="records">As above.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData("FormulaOverride 5 7", true)]
    [InlineData("FormulaOverride 5 9;FormulaRestored 9 5", false)]
    [InlineData("FormulaOverride 5 5", false)]
    [InlineData("Recalculation 5 7", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_large_calculation_does_not_hide_a_number_typed_over_a_total(string records, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        var total = await AddNumberAsync(
            world, "NUMBER", month: null, "[IN_M01] + [IN_M02]", [world.InputColumns[1], world.InputColumns[2]], manual: true);
        await AddNumberAsync(world, "FREAD", month: 3, "[NUMBER] * 3", [total]);
        await ApproveAsync(world, 3);

        await RecordsAsync(world, month: 2, total, records, firstMinute: 1);
        await UnchangedRecordsAsync(world, from: 600_000, ApprovedReadsMark.WindowRows + 1, world.Doc.DocumentId, "Recalculation");

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// A year table with a row for each month, kept in January. The approved March is out of date for its own cells only, and only for the rows they read.
    /// </summary>
    /// <param name="scope">What the formula fills.</param>
    /// <param name="writes">The month of its row; 0 - every row.</param>
    /// <param name="reads">The month of the row it reads; 0 - its own row.</param>
    /// <param name="changed">The month of the row that gets another value.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData(FormulaScope.Cell, 3, 2, 2, true)]
    [InlineData(FormulaScope.Cell, 3, 2, 1, false)]
    [InlineData(FormulaScope.Cell, 2, 1, 1, false)]
    [InlineData(FormulaScope.Row, 3, 2, 2, true)]
    [InlineData(FormulaScope.Row, 2, 1, 1, false)]
    [InlineData(FormulaScope.Column, 0, 1, 1, true)]
    [InlineData(FormulaScope.Column, 0, 0, 1, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_row_of_a_month_belongs_to_its_month(FormulaScope scope, int writes, int reads, int changed, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        var table = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: true, [1, 2, 3], "IN", "OUT");
        await AddRowFormulaAsync(world, table, scope, writes, reads);
        await ApproveAsync(world, 3);

        await JournalOfAsync(world, table, month: 1, changed - 1, "IN", "5", "7", minutes: 1);

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>The formulas of two months read two rows: the row that only February reads says nothing of March.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_row_that_another_month_reads_does_not_mark_the_approved_one()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        var table = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: true, [1, 2, 3], "IN", "OUT");
        await AddRowFormulaAsync(world, table, FormulaScope.Cell, writes: 3, reads: 2);
        await AddRowFormulaAsync(world, table, FormulaScope.Cell, writes: 2, reads: 1);
        await ApproveAsync(world, 3);

        await JournalOfAsync(world, table, month: 1, row: 0, "IN", "5", "7", minutes: 1);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await JournalOfAsync(world, table, month: 1, row: 1, "IN", "5", "7", minutes: 2);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>Records of one cell, a minute apart: origin, value before and after, <c>-</c> for none.</summary>
    private static async Task RecordsAsync(World world, int month, int column, string records, int firstMinute)
    {
        await using var db = world.Builder.CreateContext();
        var minute = firstMinute;
        foreach (var record in records.Split(';').Select(r => r.Split(' ')))
        {
            var (before, after) = (record[1] == "-" ? null : record[1], record[2] == "-" ? null : record[2]);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                 VALUES ({Now.AddMinutes(minute++)}, {Period(month)}, {world.Doc.DocumentId}, {world.Rows[month]}, N'r', {column}, {before}, {after}, 7, {record[0]})
                 """));
        }
    }

    /// <summary>A calculated column with its text; it reads the columns on the same page, of its own table or of another one.</summary>
    private static async Task<int> AddNumberAsync(
        World world, string code, int? month, string text, int[] reads, bool manual = false, int? from = null)
    {
        await using var db = world.Builder.CreateContext();
        var added = new ColumnDef(world.Doc.TableDefId, EcrCode.Create(code), Name(code), 200, CellDataType.Formula);
        if (month is { } number)
        {
            added.SetMonth(true, (byte)number);
        }

        db.ColumnDefs.Add(added);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(world.Doc.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
        formula.AssignColumn(added.Id);
        formula.SetAllowManualOverride(manual);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.AddRange(reads.Select((column, i) => FormulaDependency.ForFormula(
            formula.Id, SamePage, from ?? world.Doc.TableDefId, rowKey: null, column, filterJson: null, periodOffset: null, sortOrder: i)));
        await db.SaveChangesAsync();
        return added.Id;
    }

    /// <summary>A formula in a table whose rows are the months: it fills OUT from IN, a row formula all columns of its row.</summary>
    private static async Task AddRowFormulaAsync(World world, AddedTable table, FormulaScope scope, int writes, int reads)
    {
        await using var db = world.Builder.CreateContext();
        var rows = await db.RowDefs.Where(r => r.TableDefId == table.TableDefId).OrderBy(r => r.Ordinal).ToListAsync();
        var formula = new FormulaDef(table.TableDefId, scope, reads == 0 ? "[IN] * 2" : $"[{rows[reads - 1].RowKeyValue}].[IN] * 2", ExpressionDialect.Template);
        switch (scope)
        {
            case FormulaScope.Cell:
                formula.AssignCell(rows[writes - 1].Id, table.Columns["OUT"]);
                break;
            case FormulaScope.Row:
                formula.AssignRow(rows[writes - 1].Id);
                break;
            default:
                formula.AssignColumn(table.Columns["OUT"]);
                break;
        }

        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, SamePage, table.TableDefId, reads == 0 ? null : rows[reads - 1].RowKeyValue, table.Columns["IN"], filterJson: null,
            periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync();
    }

    /// <summary>The marked months with <c>Collection:MonthColumnRouting</c> on.</summary>
    private static async Task<int[]> MarkedWithSettingAsync(World world)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var db = world.Builder.CreateContext();
        var router = new MonthColumnRouter(
            db, new ConfigurationBuilder().AddInMemoryCollection([new(MonthColumnRouter.EnabledKey, "true")]).Build());
        var marked = await new DocumentCalcStatusStore(
                db, metadata: new MetadataCache(memory, db), columnRenames: new ColumnRenameMap(db), router: router)
            .ApprovedReadsChangedAsync(world.Doc.DocumentId, default);
        return [.. marked.Select(m => m.PeriodKey).Order()];
    }
}
