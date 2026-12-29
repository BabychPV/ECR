using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>F92 for a submitted month: the approver is told when the condition of a binding changes what a cell of the sheet shows.</content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>
    /// The column of February shows its number only in rows of the category "gas". February is submitted. After that a person changes the category of the
    /// row, a value of the whole year, and the quantity with it or not; then the settings show rows of "coal" only, so the cell is empty. If the sheet was
    /// submitted with a number in the cell, its history says that a number changed: by the save of the binding or by the next calculation.
    /// </summary>
    /// <param name="was">Category when February was submitted.</param>
    /// <param name="isNow">Category when the condition is saved.</param>
    /// <param name="quantityToo">The quantity of February is changed in the same edit.</param>
    /// <param name="expected">The history has a row about changed numbers.</param>
    [Theory]
    [InlineData("gas", "gas", false, true)]
    [InlineData("oil", "oil", false, false)]
    [InlineData("gas", "oil", true, true)]
    [InlineData("gas", "oil", false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_submitted_month_is_told_when_the_category_and_then_the_condition_change(
        string was, string isNow, bool quantityToo, bool expected)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        var category = await AddCategoryAsync(world, was);
        string Condition(string value)
            => JsonSerializer.Serialize(new Dictionary<string, string> { [category.ToString(CultureInfo.InvariantCulture)] = value });

        BindingNumbersQuestion question;
        await using (var db = world.Builder.CreateContext())
        {
            // As if it had always been so: the settings have no record of a change.
            var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
            binding.Update(Condition("gas"), isActive: true);
            await db.SaveChangesAsync();
            question = new BindingNumbersQuestion(
                binding.TableDefId, binding.ColumnDefId, binding.MethodologyId, binding.OutputCode, SwitchesOn: false,
                new ChangedCondition(Condition("gas"), Condition("coal")));
        }

        // Calculated with that condition too. Otherwise the reader of the column still holds a number from the time without a condition, and the next
        // calculation takes it off the page: a real change, but not the one that is asked about.
        await using (var again = new Harness(sql.ConnectionString, Now.AddSeconds(30)))
        {
            await again.RefreshRegistryAsync();
            for (var month = 1; month <= 3; month++)
            {
                await again.RunAsync(world, periodKey: Period(month));
                await again.RunPassesAsync(world);
            }
        }

        await CloseFebruaryAsync(world, approved: false);
        if (quantityToo)
        {
            await SetInputAsync(world, month: 2, 30m);
            await JournalAsync(world, month: 2, "10", "30", minutes: 1);
        }

        if (was != isNow)
        {
            await ChangeCategoryAsync(world, category, was, isNow, minutes: 1);
        }

        await SwitchSourceAsync(world, isActive: true, Now.AddMinutes(5), Condition("coal"));
        int noted;
        await using (var db = world.Builder.CreateContext())
        {
            noted = (await new BindingMonthStore(db).NoteSubmittedAsync(question, Now.AddMinutes(5), CancellationToken.None)).Count;
        }

        await using (var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true))
        {
            await press.RefreshRegistryAsync();
            await press.RunAsync(world, periodKey: Period(2));
            await press.RunPassesAsync(world);
        }

        Assert.Equal(quantityToo ? "M02|60" : "M02|20", await ReaderValueAsync(world, 2, "M02"));
        var told = await ChangedNumbersToldAsync(world);
        var facts = $"submitted with the category '{was}', it is '{isNow}' when the condition changes from 'gas' to 'coal'; sheets noted by the save of the "
            + $"binding: {noted}, rows of the history after the next calculation: {told}";
        output.WriteLine(facts);
        Assert.True(told > 0 == expected, $"{facts}, expected {(expected ? "at least one" : "none")}");
    }

    /// <summary>
    /// February is submitted, calculated with the condition it has. Then the category of the row and the condition change, and the cell shows what it showed:
    /// both are put back, or both are renamed alike. The next calculation finds no changed number, so the history of the sheet gets no row.
    /// </summary>
    /// <param name="last">Category of the row and of the condition at the end; "gas" - put back.</param>
    [Theory]
    [InlineData("gas")]
    [InlineData("coal")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", VanishedNumber)]
    public async Task A_submitted_month_is_told_nothing_when_category_and_condition_change_and_every_number_stays(string last)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        var category = await AddCategoryAsync(world, "gas");
        string Condition(string value)
            => JsonSerializer.Serialize(new Dictionary<string, string> { [category.ToString(CultureInfo.InvariantCulture)] = value });

        await using (var db = world.Builder.CreateContext())
        {
            // As if it had always been so: the settings have no record of a change.
            var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
            binding.Update(Condition("gas"), isActive: true);
            await db.SaveChangesAsync();
        }

        await using (var again = new Harness(sql.ConnectionString, Now.AddSeconds(30)))
        {
            await again.RefreshRegistryAsync();
            for (var month = 1; month <= 3; month++)
            {
                await again.RunAsync(world, periodKey: Period(month));
                await again.RunPassesAsync(world);
            }
        }

        await CloseFebruaryAsync(world, approved: false);
        await ChangeCategoryAsync(world, category, "gas", "oil", minutes: 1);
        await SwitchSourceAsync(world, isActive: true, Now.AddMinutes(2), Condition("oil"));
        await SwitchSourceAsync(world, isActive: true, Now.AddMinutes(3), Condition(last));
        await ChangeCategoryAsync(world, category, "oil", last, minutes: 4);

        await using (var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true))
        {
            await press.RefreshRegistryAsync();
            await press.RunAsync(world, periodKey: Period(2));
            await press.RunPassesAsync(world);
        }

        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal(0, await ChangedNumbersToldAsync(world));
    }

    /// <summary>The rows of the history of February that say that numbers changed after the submission.</summary>
    private static async Task<int> ChangedNumbersToldAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        return await db.ApprovalEvents.AsNoTracking().CountAsync(
            e => e.DocumentId == world.Doc.DocumentId && e.SheetDefId == world.Doc.SheetDefId && e.PeriodKey == Period(2)
                 && e.Action == ApprovalAction.SourceRefreshed);
    }
}
