// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedFormulaMonths.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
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

    /// <summary>A calculated column with its text; it reads the columns on the same page.</summary>
    private static async Task<int> AddNumberAsync(World world, string code, int? month, string text, int[] reads)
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
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.AddRange(reads.Select((column, i) => FormulaDependency.ForFormula(
            formula.Id, SamePage, world.Doc.TableDefId, rowKey: null, column, filterJson: null, periodOffset: null, sortOrder: i)));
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
