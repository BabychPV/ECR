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
