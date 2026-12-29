// tests/Ecr.Calculations.Tests/Scripting/ScriptTraceConditionalReadsTests.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// A step with <c>a ? b : c</c> names the inputs of the whole expression: the condition and both branches. It does not say which branch was taken.
/// </summary>
public sealed class ScriptTraceConditionalReadsTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-conditional-reads")]
    [InlineData("output Y: kg = row.A > 5 ? row.B * 2 : row.C;", 6, "A = 7, B = 3, C = 4")]
    [InlineData("output Y: kg = row.A > 9 ? row.B * 2 : row.C;", 4, "A = 7, B = 3, C = 4")]
    [InlineData("output Y: kg = row.A > 5 ? (row.B > 5 ? row.D : row.C) : row.D;", 4, "A = 7, B = 3, D = 1, C = 4")]
    [InlineData("output Y: kg = row.D + (row.A > 5 ? row.B : row.C);", 4, "D = 1, A = 7, B = 3, C = 4")]
    [InlineData("output Y: kg = Sum(G.V) > 5 ? row.B : row.C;", 3, "B = 3, C = 4")]
    public async Task A_step_names_the_inputs_of_the_condition_and_of_both_branches(string body, int value, string expected)
    {
        var output = await RunAsync(body);

        Assert.Equal((decimal)value, ScriptStand.Value(output, "Y"));
        Assert.Equal(expected, InputsOf(output, "Y"));
    }

    /// <summary>The stored inputs of the run (<c>calc.CalculationInput</c>) are the same ones.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-conditional-reads")]
    [InlineData("output Y: kg = row.A > 5 ? row.B : row.C;")]
    [InlineData("output Y: kg = (row.A > 5 ? row.B : row.C) + row.A;")]
    [InlineData("output Y: kg = row.A + (row.A > 5 ? row.B : row.C);")]
    public async Task The_stored_inputs_of_the_run_are_the_same_ones(string body)
    {
        var output = await RunAsync(body);

        Assert.Equal("A,B,C", string.Join(',', (output.Inputs ?? []).Select(i => i.ArgumentCode)));
    }

    private static async Task<CalculationOutput> RunAsync(string body)
    {
        var stand = new ScriptStand("rows from T1;\ntable G = T2;\n" + body, NumericMode.Strict);
        stand.AddTable("T1").Column("A").Column("B").Column("C").Column("D")
            .Row("R1", ("A", 7m), ("B", 3m), ("C", 4m), ("D", 1m));
        stand.AddTable("T2").Column("V").Row("G1", ("V", 10m));
        return (await stand.RunAsync("R1")).Output;
    }

    private static string InputsOf(CalculationOutput output, string step)
    {
        using var json = JsonDocument.Parse(output.Trace.First(s => s.StepCode == step && s.Detail is not null).Detail!);
        return string.Join(", ", json.RootElement.GetProperty("inputs").EnumerateArray()
            .Where(i => i.GetProperty("kind").GetString() == "arg")
            .Select(i => $"{i.GetProperty("code").GetString()} = {i.GetProperty("value").GetString()}"));
    }
}
