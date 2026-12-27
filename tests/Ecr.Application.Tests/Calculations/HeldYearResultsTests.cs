using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>Which numbers a run writes for the columns of the whole year while a month is approved.</summary>
public sealed class HeldYearResultsTests
{
    private const long Table = 7;

    [Fact]
    public void The_present_number_replaces_the_new_one_and_other_outputs_stay()
    {
        var (written, differing) = Held(Kept("R1", 20m), Kept("R2", 5m)).Apply(1, [New("R1", ("z", 60m), ("Y", 90m)), New("R2", ("Z", 5m))]);

        Assert.Equal([("R1", "Y", 90m), ("R1", "Z", 20m), ("R2", "Z", 5m)], Numbers(written));
        Assert.Equal(("COL", "R1", 1), Assert.Single(differing.Select(d => (d.ColumnCode, d.FirstRowKey, d.Rows))));
        Assert.Equal("001000000000", differing[0].MonthDigits);
    }

    [Fact]
    public void An_empty_cell_stays_empty_and_a_number_that_is_no_longer_worked_out_stays()
    {
        var (written, differing) = Held(Kept("R2", 5m)).Apply(1, [New("R1", ("Z", 60m))]);

        Assert.Equal([("R2", "Z", 5m)], Numbers(written));
        Assert.Equal(("COL", "R1", 2), Assert.Single(differing.Select(d => (d.ColumnCode, d.FirstRowKey, d.Rows))));
    }

    [Fact]
    public void A_free_row_gets_its_new_number()
    {
        var held = Held(Kept("R1", 20m)) with { FreeRows = new HashSet<string> { "NEW" } };

        var (written, differing) = held.Apply(1, [New("R1", ("Z", 20m)), New("NEW", ("Z", 7m))]);

        Assert.Equal([("NEW", "Z", 7m), ("R1", "Z", 20m)], Numbers(written));
        Assert.Empty(differing);
    }

    [Fact]
    public void A_changed_column_keeps_its_number_everywhere_it_is_approved_and_is_always_named()
    {
        var held = Held(Kept("R1", 20m)) with
        {
            FreeRows = new HashSet<string> { "NEW" },
            ChangedColumns = new HashSet<string> { "COL" },
            Unused = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Z" },
        };

        var (written, differing) = held.Apply(1, [New("R1", ("z", 20m), ("Y", 1m)), New("NEW", ("z", 7m))]);

        Assert.Equal([("R1", "Y", 1m), ("R1", "Z", 20m)], Numbers(written));
        Assert.Equal(("COL", "001000000000M", true), Assert.Single(differing.Select(d => (d.ColumnCode, d.MonthDigits, d.GaveNumber))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_waiting_number_is_written_only_for_another_column(bool unused)
    {
        var waiting = Held() with
        {
            Columns = new Dictionary<string, IReadOnlyList<string>>(),
            Waiting = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["Z"] = ["COL"] },
            ChangedColumns = new HashSet<string> { "COL" },
            Unused = unused ? new HashSet<string> { "Z" } : new HashSet<string>(),
        };

        var (written, differing) = waiting.Apply(1, [New("R1", ("Z", 60m))]);

        Assert.Equal(unused ? 0 : 1, Numbers(written).Count);
        Assert.Equal(("COL", 1, false), Assert.Single(differing.Select(d => (d.ColumnCode, d.Rows, d.GaveNumber))));
    }

    /// <summary>
    /// The number of the year was approved in t and is worked out in kg, the unit of the column, now: the page shows 5 as kg, today it would be 5000. That
    /// is named. A zero is a zero in both and is not.
    /// </summary>
    [Theory]
    [InlineData(5, 5000, 1)]
    [InlineData(0, 0, 0)]
    public void A_number_approved_in_another_unit_is_named_when_the_page_would_show_another_one(int approved, int today, int named)
    {
        const int kg = 8;
        var worked = new CalculationOutput(
            1, "R1", [Value("Z", today) with { UnitId = kg }], [], Inputs: null, Table);

        var (written, differing) = Held(Kept("R1", approved)).Apply(1, [worked]);

        Assert.Equal([("R1", "Z", (decimal)approved)], Numbers(written));
        Assert.Equal(named, differing.Count);
    }

    [Fact]
    public void One_entry_per_column_names_the_methodology_of_the_number_that_stays()
    {
        HeldYearColumn stays = new(Table, 3, "COL", "R2", 1, [3], BindingChanged: true);
        HeldYearColumn waits = new(Table, 9, "col", "R1", 4, [3], BindingChanged: true, GaveNumber: false);

        Assert.Equal((3, "R1", 4), Assert.Single(HeldYearColumn.PerColumn([waits, stays]).Select(c => (c.MethodologyId, c.FirstRowKey, c.Rows))));
    }

    private static HeldYearResults Held(params KeptYearResult[] kept)
        => new(
            Table, 3, new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["Z"] = ["COL"] },
            new HashSet<string>(), kept, [3]);

    private static KeptYearResult Kept(string row, decimal value) => new(row, Value("Z", value));

    private static CalculationOutputValue Value(string code, decimal value) => new(11, null, code, value, 1, default);

    private static CalculationOutput New(string row, params (string Code, decimal Value)[] values)
        => new(1, row, [.. values.Select(v => Value(v.Code, v.Value))], [], Inputs: null, Table);

    private static List<(string? Row, string Output, decimal Value)> Numbers(IReadOnlyList<CalculationOutput> outputs)
        => [.. outputs.SelectMany(o => o.Values.Select(v => (o.SourceRowKey, v.OutputCode.ToUpperInvariant(), v.Value))).Order()];
}
