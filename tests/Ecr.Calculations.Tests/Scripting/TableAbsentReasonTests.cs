using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Calculations.Scripting.Parity;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>F400, portion 2: a sum over a table the document does not have is no zero; a count of it is one.</summary>
public sealed class TableAbsentReasonTests
{
    private const string Kinds =
        "rows from T1;\ntable G = T2;\n"
        + "output S: kg = Sum(G.V where G.K == row.K);\n"
        + "output I: kg = IfAbsent(Sum(G.V), 5);\n"
        + "output Q: kg = Any(G) ? Sum(G.V) : 3;\n"
        + "output C: one = Count(G);\n"
        + "output A: one = Any(G) ? 1 : 0;\n";

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-2")]
    // The table is there and no row fits: a true 0, whatever the switch, and nothing to tell.
    [InlineData(true, true, "0", "0", "3", null)]
    [InlineData(true, false, "0", "0", "3", null)]
    // No table. Off: the numbers of today, and nobody says anything.
    [InlineData(false, false, "0", "0", "3", null)]
    // On: no number; the author catches it, or asks first.
    [InlineData(false, true, ExpressionErrors.NotAvailable, "5", "3", "NoTable")]
    public async Task A_sum_over_a_table_the_document_does_not_have_is_no_zero(
        bool has, bool on, string sum, string caught, string asked, string? note)
    {
        var row = await PreviewAsync(Stand(Kinds, has, on));

        Assert.Equal(sum, Of(row, "S"));
        Assert.Equal(caught, Of(row, "I"));
        Assert.Equal(asked, Of(row, "Q"));
        Assert.Equal("0", Of(row, "C"));
        Assert.Equal("0", Of(row, "A"));
        Assert.Equal(note is null ? null : [note], row.Notes);
    }

    /// <summary>Each function that gives a number tells of it; one that gives nothing already says so.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-2")]
    [InlineData("Sum(G.V)", true)]
    [InlineData("Count(G)", true)]
    [InlineData("Any(G) ? 1 : 0", true)]
    [InlineData("Min(G.V)", false)]
    [InlineData("Max(G.V)", false)]
    [InlineData("Avg(G.V)", false)]
    [InlineData("First(G.V)", false)]
    // Not read, not told.
    [InlineData("row.V > 0 ? 1 : Sum(G.V)", false)]
    public async Task A_number_out_of_a_missing_table_is_told(string expression, bool told)
    {
        var row = await PreviewAsync(Stand($"rows from T1;\ntable G = T2;\noutput X: kg = {expression};\n", has: false, on: true));

        Assert.Equal(told ? ["NoTable"] : null, row.Notes);
    }

    /// <summary>The reason passes a variable, a function and an addition, so no output of the row is a part of a sum.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-2")]
    public async Task The_reason_goes_through_what_is_built_on_it()
    {
        var row = await PreviewAsync(Stand(
            "rows from T1;\ntable G = T2;\nfunction twice(x) = x * 2;\nvar s = Sum(G.V);\noutput X: kg = twice(s) + row.V;\noutput Y: kg = IfAbsent(twice(s), 4);\n",
            has: false, on: true));

        Assert.Equal(ExpressionErrors.NotAvailable, Of(row, "X"));
        Assert.Equal("4", Of(row, "Y"));
    }

    /// <summary>Without a listener (an event of PI has no document) a sum stays as it always was; a comparison listens as a run does.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-2")]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_comparison_gives_what_a_run_gives(bool? on, bool number)
    {
        var stand = Stand("rows from T1;\ntable G = T2;\noutput X: kg = Sum(G.V);\n", has: false, on: on == true);
        var input = await stand.InputAsync("R1");
        var context = await stand.Module.PrepareAsync(
            stand.Methodology, ScriptStand.DocumentId, new PeriodKey(ScriptStand.PeriodValue), null, CancellationToken.None);

        var rows = await ParityComparer.ExecuteRowsAsync(
            ["R1"], new Dictionary<string, CalculationInput> { ["R1"] = input }, stand.Module, context, false, CancellationToken.None,
            on is null ? null : stand.HiddenOwners);

        Assert.Equal(number, rows["R1"].Values.Any(v => v.OutputCode == "X" && v.Value == 0m));
        Assert.Equal(!number, rows["R1"].HasStepError);
    }

    private static ScriptStand Stand(string text, bool has, bool on)
    {
        var stand = new ScriptStand(text) { HiddenOwners = new HiddenOwnerRules(on, PermitHistoryStarts.None) };
        stand.AddTable("T1").Column("K", Ecr.Domain.Enums.CellDataType.String).Column("V").Row("R1", ("K", "a"), ("V", 1m));
        if (has)
        {
            stand.AddTable("T2").Column("K", Ecr.Domain.Enums.CellDataType.String).Column("V");
        }

        return stand;
    }

    private static async Task<ScriptPreviewRow> PreviewAsync(ScriptStand stand)
    {
        var preview = await stand.PreviewRunner().RunAsync(
            new ScriptPreviewRequest(ScriptStand.VersionId, stand.Text, ScriptStand.DocumentId, ScriptStand.PeriodValue, null, 50), CancellationToken.None);
        return Assert.Single(preview.Tables.Single(t => t.Rows.Count > 0).Rows);
    }

    private static string? Of(ScriptPreviewRow row, string name)
    {
        var value = row.Values.Single(v => v.Name == name);
        return value.Error ?? value.Text;
    }
}
