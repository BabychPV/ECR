// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.SecondPress.cs
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-year-needs-no-second-press: a month that is calculated from a LATER one is right after one recalculation of the year. The months are
/// calculated in ascending order, so it is calculated from the old number first.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>How the number of March gets to January.</summary>
    public enum Way
    {
        /// <summary>Scripts: February reads March, January reads February.</summary>
        Scripts,

        /// <summary>A template formula of January reads a formula of March, and a script reads that formula in every month.</summary>
        Formula,
    }

    /// <summary>One press after a change in March, with everything it put in the queue: no old number, and no month out of date.</summary>
    [Theory]
    [InlineData(Way.Scripts)]
    [InlineData(Way.Formula)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task One_press_of_the_year_leaves_no_month_that_reads_a_later_one_out_of_date(Way way)
    {
        var world = await ArrangeLaterReadersAsync(way);
        var output = way == Way.Scripts ? "M01" : "Z";
        await SetInputAsync(world, month: 3, 10m);
        for (var press = 0; press < 3; press++)
        {
            await PressYearAsync(world, minutes: press * 10);
        }

        // The world is at rest: otherwise the answer below would say nothing.
        Assert.Equal(output + "|20", await ReaderValueAsync(world, 1, output));
        Assert.Empty(await StaleMonthsAsync(world));

        await SetInputAsync(world, month: 3, 30m);
        await PressYearAsync(world, minutes: 60);

        Assert.Equal(
            $"{output}|60; out of date: ",
            $"{await ReaderValueAsync(world, 1, output)}; out of date: {string.Join(", ", await StaleMonthsAsync(world))}");
    }

    /// <summary>A press after the one that changed the numbers changes nothing and marks nothing.</summary>
    [Theory]
    [InlineData(Way.Scripts)]
    [InlineData(Way.Formula)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_second_press_in_a_row_changes_nothing_and_marks_nothing(Way way)
    {
        var world = await ArrangeLaterReadersAsync(way);
        var output = way == Way.Scripts ? "M01" : "Z";
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        var before = (await ReaderValueAsync(world, 1, output), await MarksWrittenAsync(world));

        await PressYearAsync(world, minutes: 10);

        Assert.Equal(before, (await ReaderValueAsync(world, 1, output), await MarksWrittenAsync(world)));
        Assert.Equal(output + "|20", before.Item1);
        Assert.Empty(await StaleMonthsAsync(world));
    }

    /// <summary>The press of ONE month: January does not read March itself, it gets the number through February.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task The_press_of_one_month_reaches_the_months_behind_its_readers()
    {
        var world = await ArrangeLaterReadersAsync(Way.Scripts);
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        await SetInputAsync(world, month: 3, 30m);

        var passes = await PressYearAsync(world, minutes: 10, month: 3);

        // January last, after February. A mark is written for every month of the sheet, so other months may have their pass too, once.
        var ran = string.Join(", ", passes);
        Assert.True(passes.LastIndexOf(Period(1)) > passes.IndexOf(Period(2)) && passes.Count <= 4, ran);
        Assert.Equal("M01|60", await ReaderValueAsync(world, 1, "M01"));
        Assert.Empty(await StaleMonthsAsync(world));
    }

    /// <summary>
    /// January is marked and nothing waits for it: its pass was lost. The pass of February changes the number it reads, so January gets a pass, although
    /// it needs no other mark.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_month_that_has_its_mark_already_gets_the_pass_all_the_same()
    {
        var world = await ArrangeLaterReadersAsync(Way.Scripts);
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        await SetInputAsync(world, month: 3, 30m);
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, Period(3));
        foreach (var target in harness.Queue.Where(q => q.Value.PeriodKey == Period(1)).Select(q => q.Key).ToList())
        {
            harness.Queue.Remove(target);
        }

        // Otherwise the test would say nothing: January is marked, only February waits for a pass, and January still has the old number.
        Assert.Contains(Period(1), await StaleMonthsAsync(world));
        Assert.Contains(harness.Passes, p => p.PeriodKey == Period(2));
        Assert.Equal("M01|20", await ReaderValueAsync(world, 1, "M01"));
        var marks = await MarksWrittenAsync(world);

        var passes = await harness.DrainAsync();

        Assert.Equal(
            "M01|60; out of date: ",
            $"{await ReaderValueAsync(world, 1, "M01")}; out of date: {string.Join(", ", await StaleMonthsAsync(world))}");
        Assert.Equal(1, passes.Count(p => p == Period(1)));
        Assert.InRange(await MarksWrittenAsync(world), marks, marks + 1); // At most the mark February writes for March, which is calculated.
    }

    /// <summary>
    /// A number that is the same after rounding as it is stored is no change: nothing is marked, and no pass is followed by another one. The press of
    /// one month always wakes its readers, also with the numbers of before (<c>MarksSinglePeriod</c>): January, which depends on February, is among them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_difference_that_is_rounded_away_ends_the_passes()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        await AddColumnAsync(world, "Y", 2, CellDataType.Calculated);
        await AddColumnAsync(world, "V", 1, CellDataType.Calculated);
        var march = await PublishRecordedAsync(world, "M03", Code("X", 3), "row.IN[3]", " / 1000000000000", library: false);
        var february = await PublishRecordedAsync(world, "M02", Code("Y", 2), "row.X[3]", string.Empty, library: false);
        var january = await PublishRecordedAsync(world, "M01", Code("V", 1), "row.Y[2]", string.Empty, library: false);
        await DependAsync(world, february, march);
        await DependAsync(world, january, february);
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        var marks = await MarksWrittenAsync(world);

        await SetInputAsync(world, month: 3, 10.0000000001m);
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, Period(3));
        List<int> ofThePress = [.. harness.Passes.Select(p => p.PeriodKey!.Value)];

        // Otherwise the test would say nothing: February was calculated, and it had something to compare.
        Assert.Contains(Period(2), ofThePress);
        Assert.Equal(ofThePress, await harness.DrainAsync());
        Assert.Equal(marks, await MarksWrittenAsync(world));
        Assert.Empty(await StaleMonthsAsync(world));
    }

    /// <summary>An approved January keeps its number: it is told by the comparison of states, not by a pass.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task An_approved_month_behind_the_readers_keeps_its_number()
    {
        var world = await ArrangeLaterReadersAsync(Way.Scripts);
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        await ApproveAsync(world, 1, Now.AddMinutes(5));
        await SetInputAsync(world, month: 3, 30m);

        var passes = await PressYearAsync(world, minutes: 10);

        Assert.DoesNotContain(Period(1), passes);
        Assert.Equal("M02|60", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("M01|20", await ReaderValueAsync(world, 1, "M01"));
    }

    /// <summary>
    /// January and February read each other by two methodologies: the calculation refuses with words that name the circle, before it writes a number.
    /// </summary>
    /// <remarks>
    /// The publication refuses it too, but not always: here the first one was published while the column it reads had no binding. One methodology
    /// cannot close a circle, it never gets its own result; a template formula neither, it reads no result of a methodology (D-69).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task Months_that_read_each_other_are_refused_and_nothing_is_written()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var january = await PublishRecordedAsync(world, "M01", Code("X", 1), "(row.X?[2] == null ? 0 : row.X?[2])", " + 1", library: false);
        var february = await PublishRecordedAsync(world, "M02", Code("X", 2), "(row.X?[1] == null ? 0 : row.X?[1])", " + 1", library: false);
        await DependAsync(world, february, january);

        var refused = await Assert.ThrowsAsync<Ecr.Domain.Abstractions.DomainException>(() => PressYearAsync(world, minutes: 0));

        Assert.Equal("err.ECR-CALC-0422.scriptResultCycle", refused.Details!["messageKey"]);
        Assert.NotEmpty(Assert.IsType<string>(refused.Details["sheets"]));
        await using var db = world.Builder.CreateContext();
        Assert.False(await db.CalculationResults.AnyAsync(r => r.DocumentId == world.Doc.DocumentId));
        Assert.Equal(0, await MarksWrittenAsync(world));
    }

    /// <summary>
    /// The guard behind it: a month that has had all its passes in a chain gets no other one, and says so. It stays out of date and the job names it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_month_that_has_had_all_its_passes_stays_out_of_date_and_is_named()
    {
        var world = await ArrangeLaterReadersAsync(Way.Scripts);
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        await SetInputAsync(world, month: 3, 30m);
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, Period(3));

        // Only February waits, and January has been calculated in its chain as often as a month may be.
        var (target, request) = harness.Queue.Single(q => q.Value.PeriodKey == Period(2));
        var history = request.ReaderPasses;
        for (var pass = 0; pass < ReaderPassHistory.Limit; pass++)
        {
            history = ReaderPassHistory.With(history, Period(1));
        }

        harness.Queue.Clear();
        harness.Queue[target] = request with { ReaderPasses = history };

        var passes = await harness.DrainAsync();

        Assert.DoesNotContain(Period(1), passes);
        Assert.Equal("M02|60", await ReaderValueAsync(world, 2, "M02"));
        Assert.Equal("M01|20", await ReaderValueAsync(world, 1, "M01"));
        Assert.Contains(Period(1), await StaleMonthsAsync(world));
        Assert.Contains(
            harness.Messages,
            m => m.Contains(RecalculationJob.MonthsInCircleKey, StringComparison.Ordinal)
                 && m.Contains($"{Year:0000}-01", StringComparison.Ordinal));
    }

    /// <summary>TEMP: two methodologies, the first published while the column it reads has no binding.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Temp_two_methodologies_in_a_circle()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var first = await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, Code("X", 1)), "M01",
            $"rows from {world.TableCode};\noutput M01: kg = row.X?[2] == null ? 1 : row.X?[2] + 1;");
        var second = await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, Code("X", 2)), "M02",
            $"rows from {world.TableCode};\noutput M02: kg = row.X?[1] == null ? 1 : row.X?[1] + 1;");
        await DependAsync(world, second, first);

        await using var harness = new Harness(sql.ConnectionString, Now, running: true);
        await harness.RefreshRegistryAsync();
        var told = new List<string>();
        for (var press = 0; press < 2; press++)
        {
            try
            {
                await harness.RunAsync(world, periodKey: null);
                told.Add("passes " + string.Join(", ", await harness.DrainAsync()));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                told.Add(e.GetType().Name + ": " + e.Message);
            }

            told.Add($"{await ReaderValueAsync(world, 1, "M01")}, {await ReaderValueAsync(world, 2, "M02")}, stale {string.Join(",", await StaleMonthsAsync(world))}");
        }

        Assert.Fail(string.Join(" / ", told) + " / " + string.Join(" / ", harness.Messages.Where(m => m.Contains("Circle", StringComparison.Ordinal))));
    }

    /// <summary>
    /// The price for a usual template: a formula adds up the year and a script reads the total in each of twelve months. One pass per month and
    /// no more, although all of them are marked together, and none for a press that changes nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_total_of_the_year_that_a_script_reads_costs_one_pass_per_month()
    {
        const int Ceiling = 1; // Set from the first counted run.
        var world = await WithTwelveMonthsAsync(await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns));

        // Formulas all the way: a template formula never reads the result of a methodology (D-69).
        var march = await AddFormulaColumnAsync(world, "F", 3, $"[{Code("IN", 3)}] * 2", world.InputColumns[3]);
        _ = await AddFormulaColumnAsync(world, "TOTAL", null, $"[{Code("F", 3)}] * 1", march);
        await PublishRecordedAsync(world, "Z", "ZRES", "row.TOTAL", string.Empty, library: false);
        await SetInputAsync(world, month: 3, 10m);
        await PressYearAsync(world, minutes: 0);
        await PressYearAsync(world, minutes: 10);
        Assert.Equal("Z|20", await ReaderValueAsync(world, 12));

        await SetInputAsync(world, month: 3, 30m);
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        List<int> passes;
        using (var counter = new SqlClientCommandCounter(
                   new CommandTally(),
                   command =>
                   {
                       if (CountedRun.Value)
                       {
                           seen.Enqueue(command.CommandText);
                       }

                       return CountedRun.Value;
                   }))
        {
            await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(20), running: true);
            await harness.RefreshRegistryAsync();
            await harness.RunAsync(world, periodKey: null);
            CountedRun.Value = true;
            passes = await harness.DrainAsync();
            CountedRun.Value = false;
            counter.AssertObserved();
        }

        Assert.Equal("Z|60", await ReaderValueAsync(world, 1));
        Assert.Equal("Z|60", await ReaderValueAsync(world, 12));
        Assert.Empty(await StaleMonthsAsync(world));
        Assert.True(passes.Distinct().Count() == passes.Count, string.Join(", ", passes));
        Assert.Empty(await PressYearAsync(world, minutes: 30));
        Assert.True(seen.Count <= Ceiling, $"{passes.Count} passes, {seen.Count} commands\n"
            + string.Join("\n", seen.GroupBy(c => c).OrderByDescending(g => g.Count()).Select(g => $"@@{g.Count()} {Regex.Replace(g.Key, @"\s+", " ")}")));
    }

    /// <summary>A recalculation of the year, or of one month, and then all that it has put in the queue; the answer is the months of the passes.</summary>
    private async Task<List<int>> PressYearAsync(World world, int minutes, int? month = null)
    {
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes), running: true);
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, month is { } one ? Period(one) : null);
        return await harness.DrainAsync();
    }

    private static async Task<int> MarksWrittenAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {world.Doc.DocumentId} AND Origin = {CellChangeOrigins.ReadByOtherMonth}")
            .SingleAsync();
    }

    private static async Task<World> WithTwelveMonthsAsync(World world)
    {
        var instances = world.Instances.ToDictionary(p => p.Key, p => p.Value);
        var rows = world.Rows.ToDictionary(p => p.Key, p => p.Value);
        for (var month = 4; month <= 12; month++)
        {
            var added = await world.Builder.AddPeriodInstanceAsync(world.Doc, Key(month));
            instances[month] = added.TableInstanceId;
            rows[month] = added.RowIds[0];
        }

        await using var db = world.Builder.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == world.Doc.ProjectId && p.State != PeriodState.Open).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        return world with { Instances = instances, Rows = rows };
    }

    /// <summary>A template formula in a new column: of one month, or of the year.</summary>
    private static async Task<int> AddFormulaColumnAsync(World world, string code, int? month, string text, int reads)
    {
        var column = await AddColumnAsync(world, code, month, CellDataType.Decimal);
        var table = world.Doc.TableDefId;
        await using var db = world.Builder.CreateContext();
        var formula = new FormulaDef(table, FormulaScope.Column, text, ExpressionDialect.Template);
        formula.AssignColumn(column);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, table, rowKey: null, reads, filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync();
        return column;
    }

    private static async Task<int> AddColumnAsync(World world, string code, int? month, CellDataType type)
    {
        await using var db = world.Builder.CreateContext();
        var column = new ColumnDef(
            world.Doc.TableDefId, EcrCode.Create(month is { } own ? Code(code, own) : code), Name(code), 100 + code[0] + (month ?? 0), type);
        if (month is { } number)
        {
            column.SetMonth(true, (byte)number);
        }

        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        return column.Id;
    }

    private async Task<World> ArrangeLaterReadersAsync(Way way)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        if (way == Way.Scripts)
        {
            var march = await PublishRecordedAsync(world, "M03", Code("X", 3), "row.IN[3]", " * 2", library: false);
            await AddColumnAsync(world, "Y", 2, CellDataType.Calculated);
            await AddColumnAsync(world, "V", 1, CellDataType.Calculated);
            var february = await PublishRecordedAsync(world, "M02", Code("Y", 2), "row.X[3]", string.Empty, library: false);
            var january = await PublishRecordedAsync(world, "M01", Code("V", 1), "row.Y[2]", string.Empty, library: false);
            await DependAsync(world, february, march);
            await DependAsync(world, january, february);
            return world;
        }

        var source = await AddFormulaColumnAsync(world, "F", 3, $"[{Code("IN", 3)}] * 2", world.InputColumns[3]);
        await AddFormulaColumnAsync(world, "F", 1, $"[{Code("F", 3)}] * 1", source);
        await PublishRecordedAsync(world, "Z", "ZRES", "row.F[1]", string.Empty, library: false);
        return world;
    }
}
