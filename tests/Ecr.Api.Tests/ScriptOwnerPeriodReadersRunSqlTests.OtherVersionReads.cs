// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.OtherVersionReads.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F-a, F184: what only the version of the changed month knows, or knows under another name.</summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>
    /// February stands on a version with one more input, and there a methodology makes of it the column that the approved March reads.
    /// </summary>
    /// <param name="used">The methodology of that version reads the new input; otherwise nobody does.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F-a")]
    public async Task An_input_that_only_the_other_version_has_marks_the_approved_month(bool used)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await ApproveAsync(world, 3);
        var moved = await OnOtherVersionAsync(world, month: 2);
        ColumnDef extra;
        int table;
        await using (var db = world.Builder.CreateContext())
        {
            table = await db.ColumnDefs.Where(c => c.Id == moved.InputColumns[2]).Select(c => c.TableDefId).SingleAsync();
            extra = new ColumnDef(table, EcrCode.Create("EXTRA"), Name("Extra"), 300, CellDataType.Decimal);
            db.ColumnDefs.Add(extra);
            await db.SaveChangesAsync();
            await db.CalculationBindings.Where(b => b.TableDefId == table && b.OutputCode == "M02").ExecuteDeleteAsync();
        }

        var there = moved with { Doc = moved.Doc with { TableDefId = table } };
        var source = await PublishRecordedAsync(there, "M02", Code("X", 2), used ? "row.EXTRA" : "row.IN[2]", " * 2", library: false);
        await DependAsync(world, await MethodologyOfAsync(world, "Z"), source);
        Assert.Empty(await MarkedOverVersionsAsync(moved));

        await JournalAsync(
            moved with { InputColumns = new Dictionary<int, int>(moved.InputColumns) { [2] = extra.Id } }, month: 2, "7", "11", minutes: 1);

        Assert.Equal(used ? [Period(3)] : [], await MarkedOverVersionsAsync(moved));
    }

    /// <summary>The approved March reads a table by its name; February stands on a version where that table has another one, and gets a row.</summary>
    /// <param name="renamed">The move renamed the table (it is kept as pairs of its columns).</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F184")]
    public async Task A_row_added_to_a_table_that_the_move_renamed_marks_the_approved_month(bool renamed)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 3);
        var moved = await OnOtherVersionAsync(world, month: 2);
        await using var db = world.Builder.CreateContext();
        var version = await db.SheetDefs
            .Where(s => db.TableDefs.Any(t => t.SheetDefId == s.Id && db.ColumnDefs.Any(c => c.TableDefId == t.Id && c.Id == moved.InputColumns[2])))
            .Select(s => s.TemplateVersionId)
            .SingleAsync();
        var table = await db.TableDefs
            .Where(t => t.Code == source.TableCode && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version))
            .Select(t => t.Id)
            .SingleAsync();
        if (renamed)
        {
            var column = await db.ColumnDefs.Where(c => c.TableDefId == table).Select(c => c.Id).SingleAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET Code = {source.TableCode + "N"} WHERE Id = {table}");
            db.ColumnRenames.Add(new ColumnRename(source.ColumnDefId, column));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(source.ColumnDefId, column, world.Doc.ProjectId));
            await db.SaveChangesAsync();
        }

        Assert.Empty(await MarkedOverVersionsAsync(moved));

        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(1)}, {world.Doc.DocumentId}, {Period(2)}, 1, {table}, {source.Rows[2]}, N'added', {(byte)RowChangeAction.Added}, 7, N'UserEdit')
             """));

        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(moved));
    }

    /// <summary>
    /// A year can stand on two versions only with a table per month (a year layout, or a table with months in columns, moves from January). There a script
    /// takes the rows and the values of its own month: whatever February holds, March has the number it had.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F184")]
    public async Task With_a_table_per_month_a_script_takes_nothing_of_another_month()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await SetLayoutAsync(world, TemplateLayout.PerMonthCopies);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await using var harness = NewHarness();
        await PutAsync(world, source.ColumnDefId, source.Rows[3], month: 3, 4m);
        await SetInputAsync(world, month: 2, 10m);
        await harness.RunAsync(world, Period(2));
        await harness.RunAsync(world, Period(3));
        var before = await NumbersAsync(world, 3);
        Assert.Contains("Q|4", before);

        await PutAsync(world, source.ColumnDefId, source.Rows[2], month: 2, 50m);
        await SetInputAsync(world, month: 2, 30m);
        await harness.RunAsync(world, Period(2));
        Assert.Contains("Q|50", await NumbersAsync(world, 2));
        await harness.RunAsync(world, Period(3));

        Assert.Equal(before, await NumbersAsync(world, 3));
    }

    private static async Task SetLayoutAsync(World world, TemplateLayout layout)
    {
        await using var db = world.Builder.CreateContext();
        await db.TemplateVersions.Where(v => v.Id == world.Doc.TemplateVersionId).ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, layout));
    }

    private static async Task PutAsync(World world, int column, long row, int month, decimal value)
    {
        await using var db = world.Builder.CreateContext();
        var table = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.TableDefId).SingleAsync();
        var cell = await db.CellValues.SingleOrDefaultAsync(c => c.PeriodKeyValue == Period(month) && c.TableRowId == row && c.ColumnDefId == column);
        if (cell is null)
        {
            db.CellValues.Add(new CellValue(new CellAddress(Key(month), row, column), table, new CellValueData { ValueNumeric = value }));
        }
        else
        {
            cell.Apply(new CellValueData { ValueNumeric = value });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>The numbers of the methodologies in a month, <c>output|number</c>.</summary>
    private static async Task<string[]> NumbersAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var rows = await new Ecr.Infrastructure.Persistence.CalculationResultStore(db, new TestClock(Now)).ReadCurrentAsync(world.Doc.DocumentId, Period(month), default);
        return [.. rows.Select(r => FormattableString.Invariant($"{r.OutputCode}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];
    }
}
