// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.Vanished.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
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
