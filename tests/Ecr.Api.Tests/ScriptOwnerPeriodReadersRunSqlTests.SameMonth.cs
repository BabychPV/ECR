using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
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
/// fx-approved-input-changed-same-document: a methodology of an approved sheet reads another sheet of the same document. A value of that sheet
/// changed in the approved month itself marks the month too; the approved sheet, a sheet nobody reads and an unchanged value do not.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>Another sheet of the document with one table, one column and one row per month.</summary>
    private sealed record OtherSheet(int SheetDefId, string TableCode, string ColumnCode, int ColumnDefId, IReadOnlyDictionary<int, long> Rows);

    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, 2)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 1)]
    [InlineData(TemplateLayout.PerMonthCopies, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task A_value_of_another_sheet_changed_in_the_approved_month_marks_that_month(TemplateLayout layout, int month)
    {
        var world = await ArrangeAsync(layout: layout);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, month);
        Assert.Empty(await MarkedAsync(world));

        await JournalOtherAsync(world, source, month, "700", "900", minutes: 1);
        Assert.Equal([Period(month)], await MarkedAsync(world));

        // Changed back: what was approved is what the sheet would read today.
        await JournalOtherAsync(world, source, month, "900", "700.0", minutes: 2);
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>
    /// The only methodology of the approved sheet fills the column of March. With one table for the year January shows nothing of it; with a table per
    /// month the page of January has a March column too, and the number in it was calculated in January. No methodology calculates a copy of the sheet.
    /// </summary>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, false, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true, false)]
    [InlineData(TemplateLayout.PerMonthCopies, false, true)]
    [InlineData(TemplateLayout.PerMonthCopies, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task A_number_in_the_column_of_another_month_marks_the_approved_month_only_where_it_shows_it(
        TemplateLayout layout, bool ofCopy, bool marked)
    {
        var world = await ArrangeAsync(layout: layout);
        var source = await AddSheetAsync(world);
        await using (var db = world.Builder.CreateContext())
        {
            await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId).ExecuteDeleteAsync();
        }

        await ReadOtherSheetAsync(world, source);
        await using (var db = world.Builder.CreateContext())
        {
            var march = Code("X", 3);
            var filled = await db.ColumnDefs.Where(c => c.TableDefId == world.Doc.TableDefId && c.Code == march).Select(c => c.Id).SingleAsync();
            var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId);
            var version = await db.MethodologyVersions.SingleAsync(v => v.MethodologyId == binding.MethodologyId);
            var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            if (!await db.MethodologyOutputs.AnyAsync(o => o.MethodologyVersionId == version.Id))
            {
                db.MethodologyOutputs.Add(new MethodologyOutput(version.Id, EcrCode.Create("Q"), unit));
            }

            if (!await db.MethodologyReadFields.AnyAsync(f => f.MethodologyVersionId == version.Id))
            {
                db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            }

            await db.SaveChangesAsync();
            await db.CalculationBindings.Where(b => b.Id == binding.Id).ExecuteUpdateAsync(x => x.SetProperty(b => b.ColumnDefId, filled));
        }

        if (ofCopy)
        {
            await ApproveCopyAsync(world, 1);
        }
        else
        {
            await ApproveAsync(world, 1);
        }

        await JournalOtherAsync(world, source, 1, "700", "900", minutes: 1);

        int[] expected = marked ? [Period(1)] : [];
        var months = await MarkedAsync(world);
        Assert.True(
            months.SequenceEqual(expected),
            $"{layout}{(ofCopy ? ", a copy of the sheet" : string.Empty)}: January is approved, its methodology fills the column of March and reads another sheet, whose value went from 700 to 900 in January; "
            + $"called out of date: {(months.Length == 0 ? "none" : string.Join(", ", months))}");
    }

    /// <summary>
    /// The number of the approved sheet reads the other sheet only through a methodology of a third one. If it takes the typed column of the third
    /// sheet and not the result, the change does not reach it (F338.1).
    /// </summary>
    /// <param name="takesResult">The script takes the result of the methodology of the third sheet.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task A_value_read_through_a_third_sheet_marks_the_month(bool takesResult)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        var between = await AddSheetAsync(world);
        var result = await ReadOtherSheetAsync(world, source, onto: between);
        await ReadOtherSheetAsync(world, takesResult ? between with { ColumnCode = result } : between);
        await ApproveAsync(world, 2);

        await JournalOtherAsync(world, source, 2, "700", "900", minutes: 1);

        int[] expected = takesResult ? [Period(2)] : [];
        Assert.Equal(expected, await MarkedAsync(world));
    }

    /// <summary>Both sheets are approved one after the other: right after it nothing is marked, whatever was entered before.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task Sheets_approved_together_without_a_change_are_not_marked()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await JournalOtherAsync(world, source, 2, "700", "900", minutes: -1);
        await ApproveAsync(world, 2);
        await ApproveOtherAsync(world, source, 2);
        // Written again without a change after the approval, as an import does.
        await JournalOtherAsync(world, source, 2, "900", "900.00", minutes: 1);

        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>A record of the approved sheet itself, or of a sheet its methodologies don't read, says nothing about its numbers.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task The_approved_sheet_itself_and_a_sheet_nobody_reads_mark_nothing()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        var unread = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);

        await JournalAsync(world, month: 2, "10", "11", minutes: 1);
        await JournalOtherAsync(world, unread, 2, "700", "900", minutes: 2);
        // A later month of a sheet that is read is not a month the approved one reads.
        await JournalOtherAsync(world, source, 3, "700", "900", minutes: 3);

        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>The sheet returned to draft is calculated again; approved once more it stands for the values of that moment.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task The_mark_of_the_same_month_goes_when_the_sheet_is_returned()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);
        await JournalOtherAsync(world, source, 2, "700", "900", minutes: 1);
        Assert.Equal([Period(2)], await MarkedAsync(world));

        await using (var db = world.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == world.Doc.SheetDefId);
            state.Reopen(6, "correction", Now.AddMinutes(2));
            await db.SaveChangesAsync();
            Assert.Empty(await MarkedAsync(world));

            state.Submit(5, Now.AddMinutes(3));
            state.Approve(6, Now.AddMinutes(3));
            await db.SaveChangesAsync();
        }

        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>
    /// Other sheets of the last approved month may still be open. Their edits are compared again only when an approved sheet of the month
    /// reads another sheet.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task Edits_of_the_approved_month_cost_a_comparison_only_when_another_sheet_is_read(bool reads, int perEdit)
    {
        var world = await ArrangeAsync();
        var other = await AddSheetAsync(world);
        if (reads)
        {
            await ReadOtherSheetAsync(world, other);
        }

        await ApproveAsync(world, 2);
        using var cache = new CountingCache();
        await JournalOtherAsync(world, other, 2, "700", "700", minutes: 1);
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Equal(1, cache.Kept);

        for (var edit = 2; edit <= 6; edit++)
        {
            await JournalOtherAsync(world, other, 2, "700", "700", minutes: edit);
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => MarkedAsync(world, cache))));
        }

        Assert.Equal(1 + (5 * perEdit), cache.Kept);
    }

    /// <summary>More records of the month than are looked at: named when another sheet is read, never for a sheet that reads none.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task Too_many_records_of_the_approved_month_name_only_a_sheet_that_reads_another(bool reads)
    {
        var world = await ArrangeAsync();
        if (reads)
        {
            await ReadOtherSheetAsync(world, await AddSheetAsync(world));
        }

        await ApproveAsync(world, 2);
        await UnchangedRecordsAsync(world, from: 0, count: 2_500, world.Doc.DocumentId);

        Assert.Equal(reads ? new[] { Period(2) } : [], await MarkedAsync(world));
    }

    private static async Task<OtherSheet> AddSheetAsync(World world)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = world.Builder.CreateContext();
        var sheet = new SheetDef(world.Doc.TemplateVersionId, EcrCode.Create("SHO" + tag), Name("Other"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("TBO" + tag), Name("Other"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var value = new ColumnDef(table.Id, EcrCode.Create("VO" + tag), Name("value"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(value);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var rows = new Dictionary<int, long>();
        foreach (var month in world.Instances.Keys)
        {
            var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            rows[month] = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(Key(month), instance, world.Doc.DocumentId, table.Id, Now));
            db.TableRows.Add(new TableRow(Key(month), rows[month], instance, RowKey.Create("RO" + tag), 1, Now));
        }

        await db.SaveChangesAsync();
        return new OtherSheet(sheet.Id, table.Code, value.Code, value.Id, rows);
    }

    /// <summary>A methodology that sums the column of <paramref name="source"/>, bound on the first sheet or on <paramref name="onto"/>; returns the code of the column it fills.</summary>
    private static async Task<string> ReadOtherSheetAsync(World world, OtherSheet source, OtherSheet? onto = null)
    {
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        int column;
        int tableDefId;
        int unitId;
        var tableCode = onto?.TableCode ?? world.TableCode;
        await using (var db = world.Builder.CreateContext())
        {
            tableDefId = await db.TableDefs.Where(t => t.Code == tableCode).Select(t => t.Id).SingleAsync();
            var result = new ColumnDef(tableDefId, EcrCode.Create("Q" + tag), Name("Q"), 200, CellDataType.Calculated);
            db.ColumnDefs.Add(result);
            await db.SaveChangesAsync();
            column = result.Id;
            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        }

        await PublishAsync(
            world.Builder, world.Doc with { TableDefId = tableDefId }, unitId, "Q" + tag,
            $"rows from {tableCode};\ntable Src = {source.TableCode};\noutput Q: kg = Sum(Src.{source.ColumnCode});", "Q", column);
        return "Q" + tag;
    }

    private static async Task ApproveOtherAsync(World world, OtherSheet sheet, int month)
    {
        await using var db = world.Builder.CreateContext();
        var state = new ApprovalState(world.Doc.DocumentId, sheet.SheetDefId, Period(month));
        state.Submit(5, Now.AddSeconds(1));
        state.Approve(6, Now.AddSeconds(1));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private static async Task JournalOtherAsync(
        World world, OtherSheet sheet, int month, string? before, string after, int minutes, long? row = null)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(minutes)}, {Period(month)}, {world.Doc.DocumentId}, {row ?? sheet.Rows[month]}, N'r', {sheet.ColumnDefId},
                     {before}, {after}, 7, N'Import')
             """);
    }
}
