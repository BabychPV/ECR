// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.SecondPress.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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

    /// <summary>A recalculation of the year and then all that it has put in the queue.</summary>
    private async Task PressYearAsync(World world, int minutes)
    {
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes), running: true);
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, periodKey: null);
        await harness.RunFormulasAsync();
        await harness.RunPassesAsync(world);
        Assert.Empty(harness.Passes);
    }

    private async Task<World> ArrangeLaterReadersAsync(Way way)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        if (way == Way.Scripts)
        {
            var march = await PublishRecordedAsync(world, "M03", Code("X", 3), "row.IN[3]", " * 2", library: false);
            var february = await PublishRecordedAsync(world, "M02", Code("X", 2), "row.X[3]", string.Empty, library: false);
            var january = await PublishRecordedAsync(world, "M01", Code("X", 1), "row.X[2]", string.Empty, library: false);
            await DependAsync(world, february, march);
            await DependAsync(world, january, february);
            return world;
        }

        await using (var db = world.Builder.CreateContext())
        {
            var table = world.Doc.TableDefId;
            var ofMonth = new Dictionary<int, ColumnDef>();
            foreach (var month in new[] { 1, 3 })
            {
                var column = new ColumnDef(table, EcrCode.Create(Code("F", month)), Name("F"), 60 + month, CellDataType.Decimal);
                column.SetMonth(true, (byte)month);
                db.ColumnDefs.Add(ofMonth[month] = column);
            }

            await db.SaveChangesAsync();
            await AddFormulaAsync(ofMonth[3].Id, $"[{Code("IN", 3)}] * 2", world.InputColumns[3]);
            await AddFormulaAsync(ofMonth[1].Id, $"[{Code("F", 3)}] * 1", ofMonth[3].Id);

            async Task AddFormulaAsync(int column, string text, int reads)
            {
                var formula = new FormulaDef(table, FormulaScope.Column, text, ExpressionDialect.Template);
                formula.AssignColumn(column);
                db.FormulaDefs.Add(formula);
                await db.SaveChangesAsync();
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    formula.Id, dependsOnKind: 0, table, rowKey: null, reads, filterJson: null, periodOffset: null, sortOrder: 0));
                await db.SaveChangesAsync();
            }
        }

        await PublishRecordedAsync(world, "Z", "ZRES", "row.F[1]", string.Empty, library: false);
        return world;
    }
}
