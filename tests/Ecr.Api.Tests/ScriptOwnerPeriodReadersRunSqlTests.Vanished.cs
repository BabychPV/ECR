// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.Vanished.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>
/// F57: the number of February is gone, because nothing is bound to its column any more. Whatever was worked out from it in another month is an old
/// number: it is calculated again, or the month is shown as out of date.
/// </content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string VanishedNumber = "fx-vanished-number-readers";

    /// <summary>The reader passes are queued and lost, or they run.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_month_that_read_a_number_which_is_gone_does_not_look_current(bool deleted, bool passesRun)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        await UnbindSourceAsync(world, deleted);

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));
        var queued = press.Passes.Select(p => p.PeriodKey!.Value).Order().ToArray();
        if (passesRun)
        {
            await press.RunPassesAsync(world);
        }

        Assert.Equal("M02×0", await ReaderValueAsync(world, 2, "M02"));
        await NoOldNumberLooksCurrentAsync(world, queued);
    }

    /// <summary>An approved month keeps its number and is named, as after any other change of February.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task An_approved_month_that_read_a_number_which_is_gone_is_out_of_date()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        await UnbindSourceAsync(world, deleted: false);

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));
        await press.RunPassesAsync(world);

        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>The methodology fills another column too, so its results stay the same; only the column that the reader reads is empty.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_month_that_read_a_column_which_is_switched_off_does_not_look_current(bool approved)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await BindSecondColumnAsync(world);
        await CalculateYearAsync(world);
        if (approved)
        {
            await ApproveAsync(world, 3);
        }

        await SwitchSourceAsync(world, isActive: false, Now.AddMinutes(5));

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));
        var queued = press.Passes.Select(p => p.PeriodKey!.Value).Order().ToArray();
        if (approved)
        {
            await press.RunPassesAsync(world);
        }

        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        if (approved)
        {
            // The open months show the number of the year that the approval holds, as after any other change (F33).
            Assert.Equal([Period(3)], await MarkedAsync(world));
            return;
        }

        await NoOldNumberLooksCurrentAsync(world, queued);
    }

    /// <summary>
    /// Switched off and on again before the next calculation: the number is the same, so nobody is out of date. The case where it stays off is
    /// <see cref="A_month_that_read_a_column_which_is_switched_off_does_not_look_current"/>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_column_switched_off_and_on_again_before_the_calculation_marks_nobody()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await BindSecondColumnAsync(world);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        await SwitchSourceAsync(world, isActive: false, Now.AddMinutes(5));
        await SwitchSourceAsync(world, isActive: true, Now.AddMinutes(6));

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));

        Assert.Equal((0, 0), (await NumbersRecordedAsync(world), (await MarkedAsync(world)).Length));
        Assert.DoesNotContain(Period(1), await OutOfDateMonthsAsync(world));
    }

    /// <summary>What the condition of the binding does to the only row.</summary>
    public enum ConditionChange
    {
        /// <summary>The row doesn't meet it: the cell is empty.</summary>
        Empties,

        /// <summary>The row meets it: the cell keeps its number.</summary>
        Keeps,

        /// <summary>Emptied and changed back before the next calculation.</summary>
        Returns,
    }

    /// <summary>
    /// F92: the condition of the binding is another one, so the cell that the approved month read is empty, although the results are the same; also if
    /// the methodology fills no other column. A condition that leaves the cell as it was, or was changed back, marks nobody.
    /// </summary>
    [Theory]
    [InlineData(false, ConditionChange.Empties)]
    [InlineData(true, ConditionChange.Empties)]
    [InlineData(false, ConditionChange.Keeps)]
    [InlineData(false, ConditionChange.Returns)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task An_approved_month_that_read_a_column_with_another_condition_is_out_of_date_when_the_cell_changed(
        bool secondColumn, ConditionChange change)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        if (secondColumn)
        {
            await BindSecondColumnAsync(world);
        }

        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        int input;
        await using (var db = world.Builder.CreateContext())
        {
            var code = Code("IN", 2);
            input = await db.ColumnDefs.Where(c => c.TableDefId == world.Doc.TableDefId && c.Code == code).Select(c => c.Id).SingleAsync();
        }

        // The text of a number has the sixteen decimals of the store.
        string OfNumber(int number) => $$"""{"{{input}}":"{{number}}.0000000000000000"}""";
        await SwitchSourceAsync(world, isActive: true, Now.AddMinutes(5), OfNumber(change == ConditionChange.Keeps ? 10 : 11));
        if (change == ConditionChange.Returns)
        {
            await SwitchSourceAsync(world, isActive: true, Now.AddMinutes(6), "{}");
        }

        for (var minutes = 10; minutes <= 20; minutes += 10)
        {
            await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(minutes), running: true);
            await press.RefreshRegistryAsync();
            await press.RunAsync(world, periodKey: Period(2));
            await press.RunPassesAsync(world);
        }

        int[] expected = change == ConditionChange.Empties ? [Period(3)] : [];
        var marked = await MarkedAsync(world);
        var recorded = await NumbersRecordedAsync(world);
        Assert.True(
            marked.SequenceEqual(expected) && recorded == expected.Length,
            $"{change}: March is approved with {await ReaderValueAsync(world, 3)} made from the column of February; called out of date: "
            + $"{(marked.Length == 0 ? "none" : string.Join(", ", marked))}, expected {(expected.Length == 0 ? "none" : expected[0])}; "
            + $"written down {recorded} times, expected {expected.Length}");
    }

    /// <summary>
    /// F92: the column shows its number only in the rows of one category. A person changes the category and the quantity in one edit, or the quantity alone:
    /// the numbers are written down if the row showed one of them. A condition is compared as the page does it: letter by letter, with the blanks.
    /// </summary>
    [Theory]
    [InlineData("gas", "", "gas", "oil", 1)]
    [InlineData("gas", "", "oil", "gas", 1)]
    [InlineData("gas", "", "gas", "gas", 1)]
    [InlineData("gas", "", "oil", "oil", 0)]
    [InlineData("gas ", "", "gas", "gas", 0)]
    [InlineData("gas", "0", "gas", "gas", 0)]
    [InlineData("gas", " ", "gas", "gas", 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task An_approved_month_is_told_when_the_category_and_the_quantity_change_in_one_edit(
        string wanted, string beforeKey, string was, string isNow, int expected)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        var category = await AddCategoryAsync(world, was);
        var key = beforeKey + category.ToString(CultureInfo.InvariantCulture);
        await using (var db = world.Builder.CreateContext())
        {
            // As if it had always been so: the settings have no record of a change.
            var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
            binding.Update(JsonSerializer.Serialize(new Dictionary<string, string> { [key] = wanted }), isActive: true);
            await db.SaveChangesAsync();
        }

        await SetInputAsync(world, month: 2, 30m);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);
        if (was != isNow)
        {
            await ChangeCategoryAsync(world, category, was, isNow, minutes: 1);
        }

        await PressFebruaryAsync(world);

        var recorded = await NumbersRecordedAsync(world);
        var marked = await MarkedAsync(world);
        Assert.True(
            recorded == expected && (expected == 0 || marked.SequenceEqual([Period(3)])),
            $"the column shows rows with '{wanted}'; the category was '{was}' and is '{isNow}', the number of February was 20 and is 60; written down "
            + $"{recorded} times, expected {expected}; called out of date: {(marked.Length == 0 ? "none" : string.Join(", ", marked))}");
    }

    /// <summary>
    /// The category is changed, then the project moves to another version of the template, and February is calculated for the first time after that. A move
    /// leaves the records of the journal where they are, under the column of the version it left. The row showed 20 and shows nothing now, so March, approved
    /// with that 20, is out of date, as without the move. A change of another column before the move is no change of the category, whether that column kept
    /// its code or was renamed too: nothing is written down. March is out of date all the same, and was before February was calculated: its own script reads
    /// the quantity of February, which was changed after the approval.
    /// </summary>
    /// <param name="former">Code of the changed column in the version that was left.</param>
    /// <param name="renamed">What the project has renamed.</param>
    /// <param name="expected">Records.</param>
    [Theory]
    [InlineData("CAT", Renamed.Nothing, 1)]
    [InlineData("CATOLD", Renamed.ToCategory, 1)]
    [InlineData("CATOLD", Renamed.ToCategoryOneVersionLater, 1)]
    [InlineData("CATOLD", Renamed.ToAnotherColumn, 0)]
    [InlineData("CATOLD", Renamed.Nothing, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "a691-7")]
    public async Task An_approved_month_is_told_when_the_category_changed_before_a_move_to_another_version(string former, Renamed renamed, int expected)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        var category = await AddCategoryAsync(world, "gas");
        int left;
        await using (var db = world.Builder.CreateContext())
        {
            var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
            binding.Update(
                JsonSerializer.Serialize(new Dictionary<string, string> { [category.ToString(CultureInfo.InvariantCulture)] = "gas" }), isActive: true);
            await db.SaveChangesAsync();

            // The version the project has left, with its own id of the column; the document stands on the version of today.
            left = await FormerColumnAsync(world, db, former);
            if (renamed != Renamed.Nothing)
            {
                var from = renamed == Renamed.ToCategoryOneVersionLater ? await FormerColumnAsync(world, db, former) : left;
                var to = renamed == Renamed.ToAnotherColumn ? world.InputColumns[2] : category;
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId)
                     VALUES ({from}, {to}, {world.Doc.ProjectId})
                     """);
            }
        }

        await SetInputAsync(world, month: 2, 30m);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);
        Assert.Equal([Period(3)], await MarkedAsync(world));
        await ChangeCategoryAsync(world, category, "gas", "oil", minutes: 1, journaled: left);

        await PressFebruaryAsync(world);

        var recorded = await NumbersRecordedAsync(world);
        var marked = await MarkedAsync(world);
        Assert.True(
            recorded == expected && marked.SequenceEqual([Period(3)]),
            $"the category became 'oil' under the former column '{former}'; written down {recorded} times, expected {expected}; called out of date: "
            + $"{(marked.Length == 0 ? "none" : string.Join(", ", marked))}");
    }

    /// <summary>What the project has renamed on its way to the version of today.</summary>
    public enum Renamed
    {
        /// <summary>No column.</summary>
        Nothing,

        /// <summary>The changed column became the category.</summary>
        ToCategory,

        /// <summary>The changed column kept its code in the next version and became the category in the one after it.</summary>
        ToCategoryOneVersionLater,

        /// <summary>The changed column became another one.</summary>
        ToAnotherColumn,
    }

    /// <summary>The category column in a further version of the template, with the code it had there.</summary>
    private static async Task<int> FormerColumnAsync(World world, Ecr.Infrastructure.Persistence.EcrDbContext db, string code)
    {
        var version = await new Ecr.Infrastructure.Persistence.TemplateVersionStore(db).CloneAsync(
            world.Doc.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Now, CancellationToken.None);
        var column = await db.ColumnDefs
            .Where(c => c.Code == "CAT"
                        && db.TableDefs.Any(t => t.Id == c.TableDefId && t.Code == world.TableCode
                                                 && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version)))
            .Select(c => c.Id)
            .SingleAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET Code = {code} WHERE Id = {column}");
        return column;
    }

    /// <summary>
    /// F92: two outputs of one methodology share a column, each for its own rows. One of the two bindings is switched on while the number of the other
    /// changes: that number is written down as well.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_changed_number_is_told_although_another_output_of_the_column_was_switched_on()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        var category = await AddCategoryAsync(world, "gas");
        await using (var db = world.Builder.CreateContext())
        {
            var first = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
            var second = new CalculationBinding(
                world.Doc.TableDefId, first.ColumnDefId, first.MethodologyId, "M09",
                JsonSerializer.Serialize(new Dictionary<string, string> { [category.ToString(CultureInfo.InvariantCulture)] = "oil" }));
            db.CalculationBindings.Add(second);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, OldJson, NewJson, ChangedByUserId)
                VALUES ({Now.AddMinutes(5)}, 0, {CalculationBindingChange.BindingEntityType}, {second.Id}, 1, N'Update',
                        {JsonSerializer.Serialize(new { matchJson = second.MatchJson, isActive = false })},
                        {JsonSerializer.Serialize(new { matchJson = second.MatchJson, isActive = true })}, 1)
                """);
        }

        await SetInputAsync(world, month: 2, 30m);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);
        await PressFebruaryAsync(world);

        var recorded = await NumbersRecordedAsync(world);
        Assert.True(
            recorded == 1,
            $"the column of February showed 20 and shows 60, and another output of it was switched on; written down {recorded} times, expected 1");
    }

    private async Task PressFebruaryAsync(World world)
    {
        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));
        await press.RunPassesAsync(world);
        Assert.Equal("M02|60", await ReaderValueAsync(world, 2, "M02"));
    }

    /// <summary>A text column of the whole year: its value is kept in the row of the first month.</summary>
    private static async Task<int> AddCategoryAsync(World world, string value)
    {
        await using var db = world.Builder.CreateContext();
        var column = new ColumnDef(world.Doc.TableDefId, EcrCode.Create("CAT"), Name("CAT"), 130, CellDataType.String);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        db.CellValues.Add(new CellValue(
            new CellAddress(Key(1), world.Rows[1], column.Id), world.Doc.TableDefId, new CellValueData { ValueString = value }));
        await db.SaveChangesAsync();
        return column.Id;
    }

    private static async Task ChangeCategoryAsync(World world, int column, string was, string isNow, int minutes, int? journaled = null)
    {
        await using var db = world.Builder.CreateContext();
        var row = world.Rows[1];
        var cell = await db.CellValues.SingleAsync(c => c.PeriodKeyValue == Period(1) && c.TableRowId == row && c.ColumnDefId == column);
        cell.Apply(new CellValueData { ValueString = isNow });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(minutes)}, {Period(1)}, {world.Doc.DocumentId}, {row}, N'r', {journaled ?? column}, {was}, {isNow}, 7, N'UserEdit')
             """);
    }

    /// <summary>
    /// February has an approved sheet, so no run of it ever counts as full. The switch is told once: a pass for readers and a further
    /// calculation find nothing new, and March, approved after the switch, stays as it was approved.
    /// </summary>
    /// <param name="recordedBefore">
    /// The switch is written down when February is calculated; otherwise no sheet is approved then, and only the run knows about it.
    /// </param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_column_switched_off_is_told_once_in_a_month_with_an_approved_sheet(bool recordedBefore)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await BindSecondColumnAsync(world);
        var other = await AddSheetAsync(world);
        await CalculateYearAsync(world);
        if (recordedBefore)
        {
            await ApproveOtherAsync(world, other, 2);
        }

        await SwitchSourceAsync(world, isActive: false, Now.AddMinutes(5));
        await using (var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true))
        {
            await press.RefreshRegistryAsync();
            await press.RunAsync(world, periodKey: Period(2));
            await press.RunPassesAsync(world);
        }

        Assert.Equal(recordedBefore ? 1 : 0, await NumbersRecordedAsync(world));
        if (!recordedBefore)
        {
            await ApproveOtherAsync(world, other, 2);
        }

        await ApproveAsync(world, 3, Now.AddMinutes(20));
        await using var later = new Harness(sql.ConnectionString, Now.AddMinutes(30), running: true);
        await later.RefreshRegistryAsync();
        later.Queue["pass"] = new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, Period(2), TriggeredByUserId: 7, ForeignOwnerPass: true);
        await later.RunPassesAsync(world);
        await later.RunAsync(world, periodKey: Period(2));
        await later.RunAsync(world, periodKey: Period(2));

        Assert.Equal((recordedBefore ? 1 : 0, 0), (await NumbersRecordedAsync(world), (await MarkedAsync(world)).Length));
    }

    /// <summary>
    /// The column of February is switched off while its sheet is approved. The calculation of the document goes on with the other sheet and leaves this one as
    /// it was, so its own moment is still the one before the switch. Returned and calculated, it shows the number no more, and March, approved with that
    /// number, is out of date. The results are the same, the methodology fills another column too. A further calculation tells it no second time.
    /// </summary>
    /// <param name="wholeYear">The calculation between the switch and the return was of all months, not of February.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_column_switched_off_while_its_sheet_was_approved_is_told_when_the_sheet_is_returned(bool wholeYear)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await BindSecondColumnAsync(world);
        var other = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], Code("V", 2), Code("Q", 2));
        await PublishOnAsync(world, other.TableDefId, other.Columns[Code("Q", 2)], "Q02", $"rows from {other.Code};\noutput Q02: kg = row.V[2] * 2;");
        await SetCellAsync(world, other, month: 2, row: 0, Code("V", 2), 5m);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 2);
        await ApproveAsync(world, 3);
        await SwitchSourceAsync(world, isActive: false, Now.AddMinutes(5));

        await SetCellAsync(world, other, month: 2, row: 0, Code("V", 2), 7m);
        await using (var passing = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true))
        {
            await passing.RefreshRegistryAsync();
            await passing.RunAsync(world, periodKey: wholeYear ? null : Period(2));
            await passing.RunPassesAsync(world);
        }

        Assert.Equal((0, 0), (await NumbersRecordedAsync(world), (await MarkedAsync(world)).Length));

        await ReturnSheetAsync(world, world.Doc.SheetDefId, 2, minutes: 20);
        await RunMonthAsync(world, 2, minutes: 30);
        await RunMonthAsync(world, 2, minutes: 40);

        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal([Period(3)], await MarkedAsync(world));
        Assert.Equal(1, await NumbersRecordedAsync(world));
    }

    /// <summary>The number goes once: a second calculation of February finds nothing gone and calls no month out of date again.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_number_that_is_gone_already_wakes_nobody()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        await UnbindSourceAsync(world, deleted: false);
        await using (var year = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true))
        {
            await year.RefreshRegistryAsync();
            await year.RunAsync(world, periodKey: null);
            await year.RunPassesAsync(world);
        }

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(20), running: true);
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, periodKey: Period(2));

        Assert.DoesNotContain(Period(1), await OutOfDateMonthsAsync(world));
        Assert.DoesNotContain(Period(3), await OutOfDateMonthsAsync(world));
    }

    private static async Task NoOldNumberLooksCurrentAsync(World world, int[] queued)
    {
        var outOfDate = await OutOfDateMonthsAsync(world);
        var wrong = new List<string>();
        for (var month = 1; month <= 3; month++)
        {
            var value = await ReaderValueAsync(world, month);
            if (value == "Z|20" && !outOfDate.Contains(Period(month)))
            {
                wrong.Add($"month {month} shows {value}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            $"{string.Join(", ", wrong)} and looks current; out of date: [{string.Join(", ", outOfDate)}]; passes: [{string.Join(", ", queued)}]");
    }

    private static async Task BindSecondColumnAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var first = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
        var second = new ColumnDef(world.Doc.TableDefId, EcrCode.Create("X2_M02"), Name("second"), 120, CellDataType.Calculated);
        second.SetMonth(true, 2);
        db.ColumnDefs.Add(second);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(world.Doc.TableDefId, second.Id, first.MethodologyId, first.OutputCode, "{}"));
        await db.SaveChangesAsync();
    }

    /// <summary>What the settings save: the binding and the record of its change.</summary>
    private static async Task SwitchSourceAsync(World world, bool isActive, DateTime at, string? condition = null)
    {
        await using var db = world.Builder.CreateContext();
        var binding = await db.CalculationBindings
            .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02")
            .OrderBy(b => b.Id)
            .FirstAsync();
        var before = new { matchJson = binding.MatchJson, isActive = binding.IsActive };
        binding.Update(condition ?? binding.MatchJson, isActive);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, OldJson, NewJson, ChangedByUserId)
            VALUES ({at}, 0, {CalculationBindingChange.BindingEntityType}, {binding.Id}, 1, N'Update',
                    {JsonSerializer.Serialize(before)}, {JsonSerializer.Serialize(new { matchJson = binding.MatchJson, isActive })}, 1)
            """);
    }

    private static async Task UnbindSourceAsync(World world, bool deleted)
    {
        await using var db = world.Builder.CreateContext();
        var binding = db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
        Assert.Equal(1, deleted ? await binding.ExecuteDeleteAsync() : await binding.ExecuteUpdateAsync(u => u.SetProperty(b => b.IsActive, false)));
    }
}
