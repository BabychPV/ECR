// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.MonthRouting.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F180: <c>Collection:MonthColumnRouting</c> is on and the version has a page per month. A column of a month is kept in its month, everything else in the
/// first one, so a script of March takes the value from there, as in a year layout.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>After the recalculations that the edit asks for, March has the number of the new value.</summary>
    /// <param name="layout">With the year layout the routing needs no setting.</param>
    /// <param name="common">The column belongs to no month; otherwise it is the one of February.</param>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true)]
    [InlineData(TemplateLayout.PerMonthCopies, false)]
    [InlineData(TemplateLayout.PerMonthCopies, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F180")]
    public async Task An_edit_of_a_routed_column_calculates_the_months_that_read_it(TemplateLayout layout, bool common)
    {
        var (world, column, month) = await RoutedAsync(layout, common);
        await using var harness = await RoutedHarnessAsync(layout, minutes: 0);
        await harness.RunAsync(world, Period(3));
        Assert.Equal("Z|5", await ReaderValueAsync(world, 3));

        await PutAsync(world, column, world.Rows[month], month, 7m);
        await using var after = await RoutedHarnessAsync(layout, minutes: 10);
        foreach (var asked in await AskedAsync(after, world, column, month))
        {
            await after.RunAsync(world, asked);
        }

        Assert.Equal("Z|7", await ReaderValueAsync(world, 3));

        // The new number was there to be taken: a run of March gives it.
        await after.RunAsync(world, Period(3));
        Assert.Equal("Z|7", await ReaderValueAsync(world, 3));
    }

    /// <summary>Nothing recalculates after the edit (the setting is off, the document is too large): March says that its number is old.</summary>
    /// <param name="layout">With the year layout the routing needs no setting.</param>
    /// <param name="common">The column belongs to no month; otherwise it is the one of February.</param>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true)]
    [InlineData(TemplateLayout.PerMonthCopies, false)]
    [InlineData(TemplateLayout.PerMonthCopies, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F180")]
    public async Task An_edit_of_a_routed_column_marks_the_months_that_read_it(TemplateLayout layout, bool common)
    {
        var (world, column, month) = await RoutedAsync(layout, common);
        await using (var harness = await RoutedHarnessAsync(layout, minutes: 0))
        {
            await harness.RunAsync(world, Period(3));
        }

        Assert.DoesNotContain(Period(3), await OutOfDateMonthsAsync(world));

        await PutAsync(world, column, world.Rows[month], month, 7m);
        await using var edit = await RoutedHarnessAsync(layout, minutes: 10);
        await edit.UseAsync(async s =>
        {
            var record = new CellChangeRecord(
                Now.AddMinutes(10), new CellAddress(Key(month), world.Rows[month], column), world.Doc.DocumentId, "r", "5", "7", 7,
                CellChangeOrigins.UserEdit, false, null);
            await s.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
                ct => s.GetRequiredService<IAuditWriter>().WriteCellChangesAsync([record], ct), CancellationToken.None);
            return true;
        });
        await edit.MarkReadersOfEditAsync(world with { InputColumns = new Dictionary<int, int> { [month] = column } }, month);

        Assert.Contains(Period(3), await OutOfDateMonthsAsync(world));
    }

    /// <summary>The setting is off: with a page per month the edit concerns its own month and nothing else, as before.</summary>
    /// <param name="common">The column belongs to no month; otherwise it is the one of February.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F180")]
    public async Task Without_the_routing_an_edit_concerns_its_own_month_only(bool common)
    {
        var (world, column, month) = await RoutedAsync(TemplateLayout.PerMonthCopies, common);
        await using var harness = new Harness(sql.ConnectionString, Now);
        await harness.RunAsync(world, Period(3));

        await PutAsync(world, column, world.Rows[month], month, 7m);
        await using var edit = new Harness(sql.ConnectionString, Now.AddMinutes(10));
        Assert.Equal([Period(month)], await AskedAsync(edit, world, column, month));
        await edit.MarkReadersOfEditAsync(world with { InputColumns = new Dictionary<int, int> { [month] = column } }, month);

        Assert.DoesNotContain(Period(3), await OutOfDateMonthsAsync(world));
    }

    /// <summary>ZRES takes one column: the one of February, or one of no month, kept in January. It holds 5.</summary>
    private async Task<(World World, int Column, int Month)> RoutedAsync(TemplateLayout layout, bool common, string? read = null)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await SetLayoutAsync(world, layout);
        var (column, month) = (world.InputColumns[2], 2);
        await using (var db = world.Builder.CreateContext())
        {
            await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId).ExecuteDeleteAsync();
            if (common)
            {
                var added = new ColumnDef(world.Doc.TableDefId, EcrCode.Create("COMMON"), Name("Common"), 300, CellDataType.Decimal);
                db.ColumnDefs.Add(added);
                await db.SaveChangesAsync();
                (column, month) = (added.Id, 1);
            }
        }

        await PublishRecordedAsync(world, "Z", "ZRES", read ?? (common ? "row.COMMON" : "row.IN[2]"), string.Empty, library: false);
        await PutAsync(world, column, world.Rows[month], month, 5m);
        return (world, column, month);
    }

    private async Task<Harness> RoutedHarnessAsync(TemplateLayout layout, int minutes)
    {
        var year = layout == TemplateLayout.YearWithMonthColumns;
        var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes), allMonthColumns: !year);
        if (year)
        {
            await harness.RefreshRegistryAsync();
        }

        return harness;
    }

    /// <summary>The months the job of the edit asks a recalculation for.</summary>
    private static async Task<List<int>> AskedAsync(Harness harness, World world, int column, int month)
    {
        var asked = new List<int>();
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Do<PeriodKey>(p => asked.Add(p.Value)), Arg.Any<CancellationToken>()).Returns("job");
        await harness.UseAsync(s => ActivatorUtilities.CreateInstance<EditAutoRecalculation>(s, trigger).OnEditedAsync(
            world.Doc.DocumentId,
            new EditedPeriods([Period(month)])
            {
                TemplateVersionIds = new HashSet<int> { world.Doc.TemplateVersionId },
                ChangedColumns = new Dictionary<int, IReadOnlySet<int>> { [Period(month)] = new HashSet<int> { column } },
            },
            CancellationToken.None));
        return asked;
    }
}
