using System.Data.Common;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-approved-month-later-input: an approved month says that a number it reads from a LATER month, or a number that a new version of a methodology
/// changed, is another one now. Its own number never changes.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedLater = "fx-approved-month-later-input";

    /// <summary>January is approved and February is typed in: marked only if the script of January may read February.</summary>
    /// <param name="read">What the script reads.</param>
    /// <param name="marked">Whether January is marked.</param>
    [Theory(Skip = "TEMP")]
    [InlineData("row.X[2]", true)]
    [InlineData("row.X[3]", false)]
    [InlineData("row.X[period.Month + 1]", true)]
    [InlineData("row.X[period.Month - 1]", false)]
    [InlineData("row.X[period.Month]", false)]
    [InlineData("row.X_M02", true)] // by the code of the column: the number of February in every month
    [InlineData("row.X_M03", false)]
    [InlineData("row.X_M01", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task Work_in_a_later_month_marks_an_approved_one_only_if_it_may_read_it(string read, bool marked)
    {
        var world = await ArrangeReadingAsync(read);
        await ApproveAsync(world, 1);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);

        Assert.Equal(marked ? [Period(1)] : [], await MarkedAsync(world));

        // The value is put back: the approved number is the right one again.
        await JournalAsync(world, month: 2, "30", "10", minutes: 2);
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>
    /// A script may name a month column by its code. March is approved and February is typed in: the number of March is another one today only if
    /// its script takes a number of February. The number of a methodology that fills a column of one month is shown in that month, so what it reads
    /// says nothing about March.
    /// </summary>
    /// <param name="column">The month whose column the first methodology fills.</param>
    /// <param name="input">What it reads.</param>
    /// <param name="read">What the methodology of the column of the year reads; <c>null</c> - there is none.</param>
    /// <param name="marked">Whether March is marked.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(2, "row.IN_M02", "row.X_M02", true)]
    [InlineData(2, "row.IN[period.Month]", "row.X_M02", true)]
    [InlineData(2, "row.IN_M02", null, false)]
    [InlineData(1, "row.IN_M02", null, false)]
    [InlineData(3, "row.IN[period.Month]", "row.X_M03", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task A_month_column_read_by_its_code_marks_the_approved_month_only_if_it_is_of_another_one(
        int column, string input, string? read, bool marked)
    {
        var world = await ArrangeAsync();
        await using (var db = world.Builder.CreateContext())
        {
            await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId).ExecuteDeleteAsync();
        }

        await PublishRecordedAsync(world, "XM", Code("X", column), input, " * 2", library: false);
        if (read is not null)
        {
            await PublishRecordedAsync(world, "Z", "ZRES", read, string.Empty, library: false);
        }

        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);

        int[] expected = marked ? [Period(3)] : [];
        var months = await MarkedAsync(world);
        Assert.True(
            months.SequenceEqual(expected),
            $"February is typed from 10 to 30 after the approval of March, whose script reads {read ?? "nothing"}, and column {Code("X", column)} is made of "
            + $"{input}; called out of date: {(months.Length == 0 ? "none" : string.Join(", ", months))}");
    }

    /// <summary>
    /// The open months that take the number of February by the code of its column are calculated again: the publication records whose
    /// result the script takes.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task Open_months_that_read_a_result_by_the_code_of_its_column_are_calculated_again()
    {
        var world = await ArrangeReadingAsync("row.X_M02");
        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        await SetInputAsync(world, month: 2, 10m);

        await harness.RunAsync(world, periodKey: Period(2));

        Assert.Equal([Period(1), Period(3)], harness.Passes.Select(p => p.PeriodKey!.Value).Order().ToArray());
    }

    /// <summary>A kept answer stays while a later month is edited that nobody reads, and is made again for one that is read.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task A_kept_answer_depends_on_the_later_months_that_are_read()
    {
        var world = await ArrangeReadingAsync("row.IN[3]");
        await ApproveAsync(world, 1);
        using var cache = new CountingCache();
        await JournalAsync(world, month: 2, "10", "11", minutes: 1);
        Assert.Empty(await MarkedAsync(world, cache));
        await JournalAsync(world, month: 2, "11", "12", minutes: 2);
        Assert.Empty(await MarkedAsync(world, cache));
        Assert.Equal(1, cache.Kept);

        await JournalAsync(world, month: 3, "10", "11", minutes: 3);
        Assert.Equal([Period(1)], await MarkedAsync(world, cache));
        Assert.Equal(2, cache.Kept);
    }

    /// <summary>A world whose result column of the table is calculated from what is given.</summary>
    private async Task<World> ArrangeReadingAsync(string read)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await using (var db = world.Builder.CreateContext())
        {
            await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "Z").ExecuteDeleteAsync();
        }

        var reader = await PublishRecordedAsync(world, "Z", "ZRES", read, string.Empty, library: false);
        await DependAsync(world, reader, await MethodologyOfAsync(world, "M02"));
        return world;
    }

    /// <summary>
    /// A new version of the source changes the number of February without any edit. The approved March keeps its number and is marked; when a
    /// third version brings the number back, the mark goes.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task A_number_that_a_new_version_changed_marks_the_approved_month_until_it_is_back()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        await ApproveAsync(world, 3);
        await using (var press = await ChangeAsync(world, Change.NewVersion))
        {
            await press.RunAsync(world, periodKey: Period(2));
            await press.RunPassesAsync(world);
        }

        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Equal([Period(3)], await MarkedAsync(world));

        await WithdrawNewVersionAsync(world);
        await using var back = new Harness(sql.ConnectionString, Now.AddMinutes(20));
        await back.RefreshRegistryAsync();
        await back.RunAsync(world, periodKey: Period(2));
        await back.RunPassesAsync(world);

        Assert.Equal("Z|20", await ReaderValueAsync(world, 3));
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>No approved sheet, no record: the numbers of ordinary months are not written down.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task Without_an_approved_month_no_numbers_are_recorded()
    {
        var world = await ArrangeReadersAsync(Change.NewVersion, Library.None);
        await CalculateYearAsync(world);
        await using (var press = await ChangeAsync(world, Change.NewVersion))
        {
            await press.RunAsync(world, periodKey: Period(2));
        }

        Assert.Equal(0, await NumbersRecordedAsync(world));
        await ApproveAsync(world, 3);
        await WithdrawNewVersionAsync(world);
        await using var later = new Harness(sql.ConnectionString, Now.AddMinutes(20));
        await later.RefreshRegistryAsync();
        await later.RunAsync(world, periodKey: Period(2));
        Assert.Equal(1, await NumbersRecordedAsync(world));
    }

    /// <summary>AC-P: the commands of the answer do not depend on how many months are approved or typed in.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedLater)]
    public async Task The_commands_of_the_answer_do_not_grow_with_the_months()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await ApproveAsync(world, 1);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);
        var one = await CommandsAsync(world);
        await JournalAsync(world, month: 3, "10", "30", minutes: 1);
        await ApproveAsync(world, 2);
        await ApproveAsync(world, 3);
        var three = await CommandsAsync(world);

        Assert.Equal(one, three);
    }

    private static async Task WithdrawNewVersionAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        await db.MethodologyVersions.Where(v => v.Version == "2.0" && db.CalculationBindings.Any(b =>
                b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02" && b.MethodologyId == v.MethodologyId))
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, TemplateVersionStatus.Draft));
    }

    private static async Task<int> NumbersRecordedAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var head = MonthNumbers.Head(world.Doc.DocumentId);

        // The text is compared and read as JSON by the reading side: not one character may differ from what older versions wrote.
        const string shape = "{\"numbers\":\"%\"}";
        Assert.Equal(0, await db.Database
            .SqlQuery<int>(
                $"""
                 SELECT COUNT(*) AS Value FROM aud.StructureChange
                  WHERE Operation = {MonthNumbers.Operation} AND CorrelationId LIKE {head} + N'%'
                    AND (OldJson NOT LIKE {shape} OR LEN(OldJson) <> 78 OR NewJson NOT LIKE {shape} OR LEN(NewJson) <> 78)
                 """)
            .SingleAsync());
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.StructureChange WHERE Operation = {MonthNumbers.Operation} AND CorrelationId LIKE {head} + N'%'")
            .SingleAsync();
    }

    private async Task<int> CommandsAsync(World world)
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        Assert.NotEmpty(await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(world.Doc.DocumentId, default));
        return counter.Count;
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
