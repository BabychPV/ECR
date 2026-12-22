// tests/Ecr.Infrastructure.Tests/Jobs/YearLayoutCalculatedRoutingSqlTests.Overlay.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-atomic-visibility review MED-4: the year view of a YearWithMonthColumns table reads the computed month
/// columns of their owners (<c>MonthRoutedCellStore.OverlayComputedAsync</c>) - inside a recalculation step those reads must
/// see the owners' computed but unwritten formulas (<see cref="FormulaOverlay"/>), not the stored previous values.
/// </summary>
public sealed partial class YearLayoutCalculatedRoutingSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-recalc-atomic-visibility")]
    public async Task Year_view_reads_an_owner_month_column_from_the_formula_layer_inside_a_step()
    {
        var world = await ArrangeAsync();
        for (var m = 1; m <= 12; m++)
        {
            await SetCellAsync(world, m, world.CalcMonth[m], 100m + m, calculated: true);
        }

        // Unwritten formulas of the step: owner 5 - a changed CM5 (555), owner 7 - CM7 became empty, owner 8 - the first
        // evaluation of CM8 (no stored cell yet).
        await ExecuteAsync($"DELETE FROM doc.CellValue WHERE PeriodKey = {Period(8)} AND ColumnDefId = {world.CalcMonth[8]}");
        using var layer = FormulaOverlay.Begin();
        FormulaOverlay.Put(world.Others[5].TableInstanceId, [Pending(world, 5, 555m)]);
        FormulaOverlay.Put(world.Others[7].TableInstanceId, [Pending(world, 7, null)]);
        FormulaOverlay.Put(world.Others[8].TableInstanceId, [Pending(world, 8, 808m)]);

        await using var db = world.Builder.CreateContext();
        var router = new MonthColumnRouter(db, Flag(false), YearRegistry(world));
        var store = new MonthRoutedCellStore(new NormalizedCellStore(db), router, world.Metadata, db);
        var slice = await store.ReadSliceAsync(world.Doc.TableInstanceId, Key(Anchor), CancellationToken.None);

        Assert.Equal(555m, ValueOf(slice, world.Doc.RowIds[0], world.CalcMonth[5]));
        Assert.Null(ValueOf(slice, world.Doc.RowIds[0], world.CalcMonth[7]));
        Assert.Equal(808m, ValueOf(slice, world.Doc.RowIds[0], world.CalcMonth[8]));
        Assert.Equal(106m, ValueOf(slice, world.Doc.RowIds[0], world.CalcMonth[6]));

        // One cell per address: the layer replaces the owner value, it does not add a second one.
        Assert.Single(slice, c => c.Address.ColumnDefId == world.CalcMonth[5]);
        Assert.Single(slice, c => c.Address.ColumnDefId == world.CalcMonth[8]);
    }

    private CellRecord Pending(World world, int month, decimal? value)
        => new(
            new CellAddress(Key(month), RowOf(world, month), world.CalcMonth[month]),
            world.Doc.TableDefId,
            new CellValueData { ValueNumeric = value, IsCalculated = true, IsEmpty = value is null });
}
