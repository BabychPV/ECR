// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedFormulas.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F210: a formula of an approved month reads another month. The number stays, and the month is told out of date as soon as the value it was made of is
/// another one. The sheet has no methodology here, so every mark comes from the formula.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedFormulas = "approved-month-formula-out-of-date";
    private const byte SamePage = 0;
    private const byte MonthsBack = 3;
    private const byte FixedMonth = 5;

    /// <summary>Every month keeps its own page. March reads the page of the month before, or of a fixed month, and no other.</summary>
    /// <param name="kind"><c>[Period:-1]</c> or <c>[Period:#k]</c>.</param>
    /// <param name="offset">The offset, or the number of the month.</param>
    /// <param name="read">The month it reads.</param>
    /// <param name="other">A month it does not read.</param>
    [Theory]
    [InlineData(MonthsBack, -1, 2, 1)]
    [InlineData(MonthsBack, -2, 1, 2)]
    [InlineData(FixedMonth, 1, 1, 2)]
    [InlineData(FixedMonth, 2, 2, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task Only_the_month_that_the_formula_reads_marks_the_approved_month(byte kind, int offset, int read, int other)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        var column = world.InputColumns[1];
        await AddFormulaAsync(world, "FREAD", month: null, kind, (short)offset, column);
        await ApproveAsync(world, 3);

        await CellAsync(world, other, column, "5", "7", minutes: 1);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await CellAsync(world, read, column, "5", "7", minutes: 2);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));

        await CellAsync(world, read, column, "7", "5.0", minutes: 3);
        Assert.Empty(await MarkedOverVersionsAsync(world));
    }

    /// <summary>A column the formula does not read marks nothing, and neither does the approved page itself.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task Another_column_and_the_approved_page_mark_nothing()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[1]);
        await ApproveAsync(world, 3);

        await CellAsync(world, 2, world.InputColumns[2], "5", "7", minutes: 1);
        await CellAsync(world, 3, world.InputColumns[1], "5", "7", minutes: 1);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await CellAsync(world, 2, world.InputColumns[1], "5", "7", minutes: 2);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// A year keeps the number of February once. The approved March reads it in its own column, through the month before or directly. A formula of the
    /// column of another month and a total of the year say nothing of March.
    /// </summary>
    /// <param name="ofMonth">The month of the column with the formula; 0 - a column of the year.</param>
    /// <param name="kind">How it reads.</param>
    /// <param name="offset">The offset.</param>
    /// <param name="marked">Whether March is out of date.</param>
    [Theory]
    [InlineData(3, MonthsBack, -1, true)]
    [InlineData(3, SamePage, 0, true)]
    [InlineData(1, SamePage, 0, false)]
    [InlineData(0, SamePage, 0, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task In_a_year_only_the_formula_of_the_approved_month_marks_it(int ofMonth, byte kind, int offset, bool marked)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        await AddFormulaAsync(world, "FREAD", ofMonth == 0 ? null : ofMonth, kind, offset == 0 ? null : (short)offset, world.InputColumns[2]);
        await ApproveAsync(world, 3);

        await CellAsync(world, 2, world.InputColumns[2], "5", "7", minutes: 1);

        Assert.Equal(marked ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>The formula names a row: a value of another row marks nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_value_of_a_row_that_the_formula_does_not_read_marks_nothing(bool thisRow)
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(
            world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[1], thisRow ? await RowKeyAsync(world, 2) : "ANOTHER_ROW");
        await ApproveAsync(world, 3);

        await CellAsync(world, 2, world.InputColumns[1], "5", "7", minutes: 1);

        Assert.Equal(thisRow ? [Period(3)] : [], await MarkedOverVersionsAsync(world));
    }

    /// <summary>A copy of the sheet reads the copy of the month before, the original the original.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_copy_of_the_sheet_and_the_original_do_not_mark_each_other()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        var column = world.InputColumns[1];
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, column);
        await ApproveAsync(world, 3);
        var (copy, rowOfCopy) = await AddSheetCopyAsync(world, 1, 2);

        await CellAsync(world, 2, column, "5", "7", minutes: 1, rowOfCopy[2]);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await using (var db = world.Builder.CreateContext())
        {
            var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(2), copy);
            state.Submit(userId: 5, Now);
            state.Approve(userId: 6, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        await CellAsync(world, 1, column, "5", "7", minutes: 1);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await CellAsync(world, 1, column, "5", "7", minutes: 2, rowOfCopy[1]);
        Assert.Equal([Period(2)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>The month before stands on another version of the template: the same column has another id there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_month_on_another_template_version_marks_the_approved_month()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[2]);
        await ApproveAsync(world, 3);
        var moved = await OnOtherVersionAsync(world, month: 2);
        Assert.NotEqual(world.InputColumns[2], moved.InputColumns[2]);

        await CellAsync(moved, 2, moved.InputColumns[2], "5", "7", minutes: 1);

        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(moved));
    }

    /// <summary>
    /// February stands on a version with an input that the version of March does not have. No formula of March can name it, so its value alone marks
    /// nothing. It reaches March through a calculated column that both versions have, and the new number of that column marks March.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task An_input_that_only_the_other_version_has_marks_through_the_number_that_both_have()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[2]);
        await ApproveAsync(world, 3);
        var moved = await OnOtherVersionAsync(world, month: 2);
        int onlyThere;
        await using (var db = world.Builder.CreateContext())
        {
            var common = moved.InputColumns[2];
            var table = await db.ColumnDefs.Where(c => c.Id == common).Select(c => c.TableDefId).SingleAsync();
            var added = new ColumnDef(table, EcrCode.Create("ONLYNEW"), Name("ONLYNEW"), 201, CellDataType.Decimal);
            db.ColumnDefs.Add(added);
            await db.SaveChangesAsync();
            onlyThere = added.Id;
        }

        await CellAsync(moved, 2, onlyThere, null, "7", minutes: 1);
        Assert.Empty(await MarkedOverVersionsAsync(moved));

        await RecordsAsync(moved, 2, moved.InputColumns[2], "Recalculation 5 7", firstMinute: 2);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(moved));
    }

    /// <summary>
    /// Two numbers that March reads changed, that of February first. The page says since when March is out of date: since the first of them, whichever is
    /// met first in the journal.
    /// </summary>
    /// <param name="byFormula">A formula reads them, or a methodology.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task Of_two_changes_the_earlier_one_is_shown(bool byFormula)
    {
        var world = byFormula ? await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies) : await ArrangeAsync();
        if (byFormula)
        {
            await AddFormulaAsync(world, "FREAD1", month: null, MonthsBack, -1, world.InputColumns[2]);
            await AddFormulaAsync(world, "FREAD2", month: null, MonthsBack, -2, world.InputColumns[1]);
        }

        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 1, "7", "11", minutes: 5);
        await JournalAsync(world, month: 2, "7", "11", minutes: 1);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var db = world.Builder.CreateContext();

        var marked = await new DocumentCalcStatusStore(db, metadata: new MetadataCache(memory, db), columnRenames: new ColumnRenameMap(db))
            .ApprovedReadsChangedAsync(world.Doc.DocumentId, default);

        Assert.Equal([(Period(3), Now.AddMinutes(1))], marked.Select(m => (m.PeriodKey, m.Since!.Value)));
    }

    /// <summary>The column came to the template after the approval: the approved month does not have it, so nothing in it is out of date.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_column_that_the_approved_month_does_not_have_marks_nothing()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        var column = world.InputColumns[1];
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, column);
        await ApproveAsync(world, 3);
        await CellAsync(world, 2, column, null, "7", minutes: 1);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));

        await using (var db = world.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                 SELECT Id, {column} FROM wf.ApprovalState WHERE DocumentId = {world.Doc.DocumentId} AND PeriodKey = {Period(3)}
                 """));
        }

        Assert.Empty(await MarkedOverVersionsAsync(world));

        // The approval of April has the column: it has no pair, and the one of March says nothing of it, although both are of one moment.
        // April gets its own table first: an approval of a month without a table of the sheet has no number that could be out of date.
        await world.Builder.AddPeriodInstanceAsync(world.Doc, Key(4));
        await ApproveAsync(world, 4);
        await CellAsync(world, 3, column, null, "7", minutes: 1);
        Assert.Equal([Period(4)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>A deleted row leaves no record of its cells, and the sum over the rows is another one. An added row has records of its values.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task A_row_deleted_in_the_month_that_is_read_marks_the_approved_month()
    {
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[1]);
        await ApproveAsync(world, 3);

        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Added, Now.AddMinutes(1), row: 900000001);
        await RowJournalAsync(world, sheet: null, 1, RowChangeAction.Deleted, Now.AddMinutes(1));
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Deleted, Now.AddMinutes(2));
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// The price of the answer once the version is in memory: the same commands for one approved month and for two, and without a formula that reads
    /// another month the versions and the search for the sheets alone.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedFormulas)]
    public async Task The_commands_do_not_grow_with_the_approved_months()
    {
        var plain = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await ApproveAsync(plain, 3);
        await CellAsync(plain, 2, plain.InputColumns[1], "5", "7", minutes: 1);
        var none = await AnswerAsync(plain);

        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(world, "FREAD", month: null, MonthsBack, -1, world.InputColumns[1]);
        await ApproveAsync(world, 3);
        await CellAsync(world, 2, world.InputColumns[1], "5", "7", minutes: 1);
        var one = await AnswerAsync(world);
        await ApproveAsync(world, 2);
        await CellAsync(world, 1, world.InputColumns[1], "5", "7", minutes: 1);
        var two = await AnswerAsync(world);

        output.WriteLine($"commands: no such formula {none.Commands}, one approved month {one.Commands}, two {two.Commands}");
        Assert.Empty(none.Marked);
        Assert.Equal([Period(3)], one.Marked);
        Assert.Equal([Period(2), Period(3)], two.Marked);
        Assert.Equal(2, none.Commands);
        Assert.Equal(one.Commands, two.Commands);
    }

    /// <summary>The second answer: the first one reads the versions into memory.</summary>
    private async Task<(int[] Marked, int Commands)> AnswerAsync(World world)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var (marked, commands) = (Array.Empty<int>(), 0);
        for (var i = 0; i < 2; i++)
        {
            var counter = new ReadingCommands();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            marked = await MarkedOverVersionsAsync(world, db, memory);
            commands = counter.Count;
        }

        return (marked, commands);
    }

    private async Task<World> ArrangeWithoutMethodologyAsync(TemplateLayout layout)
    {
        var world = await ArrangeAsync(layout: layout);
        await using var db = world.Builder.CreateContext();
        Assert.Equal(2, await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(b => b.IsActive, false)));
        return world;
    }

    /// <summary>A calculated column whose formula reads <paramref name="column"/>, with its edge in the graph as a publication writes it.</summary>
    private static async Task AddFormulaAsync(
        World world, string code, int? month, byte kind, short? offset, int column, string? rowKey = null)
    {
        await using var db = world.Builder.CreateContext();
        var added = new ColumnDef(world.Doc.TableDefId, EcrCode.Create(code), Name(code), 200, CellDataType.Formula);
        if (month is { } number)
        {
            added.SetMonth(true, (byte)number);
        }

        db.ColumnDefs.Add(added);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(world.Doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(added.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, kind, world.Doc.TableDefId, rowKey, column, filterJson: null, offset, sortOrder: 0));
        await db.SaveChangesAsync();
    }

    /// <summary>One record of the journal: the value of a cell of a month became another one.</summary>
    private static async Task CellAsync(World world, int month, int column, string? before, string after, int minutes, long? row = null)
    {
        await using var db = world.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(minutes)}, {Period(month)}, {world.Doc.DocumentId}, {row ?? world.Rows[month]}, N'r', {column}, {before}, {after}, 7, N'Import')
             """));
    }

    private static async Task<string> RowKeyAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var (period, id) = (Period(month), world.Rows[month]);
        return await db.TableRows.Where(r => r.PeriodKeyValue == period && r.Id == id).Select(r => r.RowKeyValue).SingleAsync();
    }

    /// <summary>A copy of the sheet with one row in each of the months.</summary>
    private async Task<(long Id, Dictionary<int, long> Rows)> AddSheetCopyAsync(World world, params int[] months)
    {
        await using var db = world.Builder.CreateContext();
        var original = new DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var rows = new Dictionary<int, long>();
        foreach (var month in months)
        {
            var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            rows[month] = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(Key(month), instance, world.Doc.DocumentId, world.Doc.TableDefId, Now, copy.Id));
            db.TableRows.Add(new TableRow(Key(month), rows[month], instance, RowKey.Create("COPIED"), 1, Now));
        }

        await db.SaveChangesAsync();
        return (copy.Id, rows);
    }
}
