using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// integ-recalc-atomic-visibility (DESIGN 1, step 2): unwritten formula values of a recalculation step take precedence over
/// stored ones for slice reads inside the step's execution context, and only there.
/// </summary>
public sealed class FormulaOverlayTests
{
    private static readonly PeriodKey Period = new(202603);

    private static CellRecord Cell(long row, int column, decimal value)
        => new(new CellAddress(Period, row, column), 7, new CellValueData { ValueNumeric = value, IsCalculated = true });

    [Fact]
    public void A_read_of_one_period_gets_no_added_cell_of_another_period()
    {
        // Review LOW-2: a layer may hold cells of an instance in two periods (a year-layout instance read per period).
        using var scope = FormulaOverlay.Begin();
        var other = new PeriodKey(202604);
        FormulaOverlay.Put(5, [Cell(2, 10, 42m), new CellRecord(new CellAddress(other, 3, 10), 7, new CellValueData { ValueNumeric = 7m })]);

        var result = FormulaOverlay.Apply(5, [], periodKey: Period.Value);

        Assert.Equal([42m], result.Select(c => c.Value.ValueNumeric!.Value));
        Assert.Equal(2, FormulaOverlay.Apply(5, []).Count);
    }

    [Fact]
    public void Without_a_layer_the_slice_is_returned_unchanged()
    {
        IReadOnlyList<CellRecord> slice = [Cell(1, 10, 1m)];

        FormulaOverlay.Put(5, [Cell(1, 10, 99m)]);

        Assert.False(FormulaOverlay.IsActive);
        Assert.Same(slice, FormulaOverlay.Apply(5, slice));
    }

    [Fact]
    public void Pending_value_replaces_stored_and_new_cell_is_added()
    {
        using var scope = FormulaOverlay.Begin();
        FormulaOverlay.Put(5, [Cell(1, 10, 99m), Cell(2, 10, 42m)]);

        var result = FormulaOverlay.Apply(5, [Cell(1, 10, 1m), Cell(1, 11, 3m)]);

        Assert.Equal([99m, 3m, 42m], result.Select(c => c.Value.ValueNumeric!.Value));
        Assert.Equal(new CellAddress(Period, 2, 10), result[2].Address);
    }

    [Fact]
    public void Pending_empty_value_overrides_a_stored_number()
    {
        using var scope = FormulaOverlay.Begin();
        FormulaOverlay.Put(5, [new CellRecord(new CellAddress(Period, 1, 10), 7, CellValueData.Empty)]);

        var result = FormulaOverlay.Apply(5, [Cell(1, 10, 1m)]);

        Assert.True(Assert.Single(result).Value.IsEmpty);
    }

    [Fact]
    public void Row_filter_limits_added_cells_and_other_instances_are_untouched()
    {
        using var scope = FormulaOverlay.Begin();
        FormulaOverlay.Put(5, [Cell(1, 10, 99m), Cell(2, 10, 42m)]);
        IReadOnlyList<CellRecord> other = [Cell(1, 10, 1m)];

        Assert.Equal([99m], FormulaOverlay.Apply(5, [], new HashSet<long> { 1 }).Select(c => c.Value.ValueNumeric!.Value));
        Assert.Same(other, FormulaOverlay.Apply(6, other));
    }

    [Fact]
    public void Batch_apply_adds_instances_that_had_no_stored_cells()
    {
        using var scope = FormulaOverlay.Begin();
        FormulaOverlay.Put(6, [Cell(3, 10, 5m)]);
        var slices = new Dictionary<long, IReadOnlyList<CellRecord>> { [5] = [Cell(1, 10, 1m)] };

        var result = FormulaOverlay.Apply([5, 6], slices);

        Assert.Same(slices[5], result[5]);
        Assert.Equal(5m, Assert.Single(result[6]).Value.ValueNumeric);
    }

    [Fact]
    public async Task Child_async_flows_see_the_layer_and_it_ends_with_the_scope()
    {
        var scope = FormulaOverlay.Begin();
        FormulaOverlay.Put(5, [Cell(1, 10, 99m)]);

        // An orchestrator branch: a child flow reads the layer and may add to it.
        var seen = await Task.Run(() =>
        {
            FormulaOverlay.Put(5, [Cell(2, 10, 7m)]);
            return FormulaOverlay.Apply(5, []).Count;
        });
        Assert.Equal(2, seen);

        scope.Dispose();
        Assert.False(FormulaOverlay.IsActive);
        Assert.Empty(FormulaOverlay.Apply(5, []));
    }
}
