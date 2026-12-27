// tests/Ecr.Calculations.Tests/Scripting/ScriptTraceMonthReadsTests.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// A person who asks where a number comes from reads the inputs of its steps. A number read by month (<c>row.Volume[2]</c>) is one of them:
/// each month on its own, by the column it is kept in, with its value and unit.
/// </summary>
public sealed class ScriptTraceMonthReadsTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-month-reads")]
    [InlineData("output Y: kg = row.Volume[2] + row.Volume[3];")]
    [InlineData("var m = 2;\noutput Y: kg = row.Volume[m] + row.Volume[m + 1];")]
    [InlineData("output Y: kg = row.Volume[2] + row.Volume[3] + row.Volume[2] * 0;")]
    public async Task Each_month_a_step_reads_is_an_input_with_its_column_value_and_unit(string body)
    {
        var output = await RunAsync(body);

        Assert.Equal(18m, ScriptStand.Value(output, "Y"));
        Assert.Equal("Volume_M02 = 7 kg in Volume_M02; Volume_M03 = 11 kg in Volume_M03", ArgumentsOf(output, "Y"));
    }

    /// <summary>There is no such column: the step names what the script asked for.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-month-reads")]
    public async Task A_month_without_a_column_is_named_as_the_script_names_it()
    {
        var output = await RunAsync("output Y: kg = row.Volume[9];");

        Assert.Equal("Volume = #ARG  in Volume", ArgumentsOf(output, "Y"));
    }

    /// <summary>
    /// The step says what was read; the stored inputs of the run (<c>calc.CalculationInput</c>) don't grow by a row per month, and a column
    /// that is read by its code too keeps its row.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-month-reads")]
    [InlineData("output Y: kg = row.Volume[2] + row.Volume[3];", "")]
    [InlineData("output Y: kg = row.Volume_M02 + row.Volume[2];", "Volume_M02")]
    [InlineData("output Y: kg = row.Volume[2] + row.Volume_M02;", "Volume_M02")]
    public async Task The_stored_inputs_of_the_run_do_not_grow(string body, string stored)
    {
        var output = await RunAsync(body);

        Assert.Equal(stored, string.Join(',', output.Inputs!.Select(i => i.ArgumentCode)));
    }

    private static async Task<CalculationOutput> RunAsync(string body)
    {
        var stand = new ScriptStand("rows from T1;\n" + body, NumericMode.Strict);
        stand.AddTable("T1").Column("Volume_M02", month: 2).Column("Volume_M03", month: 3)
            .Row("R1", ("Volume_M02", 7m), ("Volume_M03", 11m));
        return await stand.RunArgumentsAsync(
            new CalculationArgument("Volume_M02", 7m, null, 1), new CalculationArgument("Volume_M03", 11m, null, 1));
    }

    /// <summary>The cells the step names as its inputs: code, value, unit and column.</summary>
    private static string ArgumentsOf(CalculationOutput output, string step)
    {
        using var json = JsonDocument.Parse(output.Trace.First(s => s.StepCode == step && s.Detail is not null).Detail!);
        return string.Join("; ", json.RootElement.GetProperty("inputs").EnumerateArray()
            .Where(i => i.GetProperty("kind").GetString() == "arg")
            .Select(i => $"{i.GetProperty("code").GetString()} = {i.GetProperty("value").GetString()} {i.GetProperty("unit").GetString()} "
                         + $"in {i.GetProperty("cell").GetProperty("column").GetString()}"));
    }
}
