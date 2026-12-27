// tests/Ecr.Calculations.Tests/Scripting/ScriptTraceDependenciesTests.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// A step records every table and column its value rests on, so that the panel follows the rights of the reader: its own row, the values it is
/// made of, its conditions, the months it asks for.
/// </summary>
public sealed class ScriptTraceDependenciesTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData("output Y: kg = First(G.V where G.K == row.K);", "500 K; 501 K,V")]
    [InlineData("output Y: kg = Count(G where G.V == Max(H.W));", "501 V; 502 W")]
    [InlineData("output Y: kg = Sum(G.V[row.M]);", "500 M; 501 V_M02")]
    [InlineData("output Y: kg = row.P[row.M];", "500 M,P_M02")]
    [InlineData("var a = row.A;\nvar b = a * 2;\noutput Y: kg = b > 5 ? Sum(H.W) : 0;", "500 A; 502 W")]
    [InlineData("var a = Sum(G.V);\noutput Y: kg = a > 5 ? Sum(H.W) : 0;", "501 V; 502 W")]
    [InlineData("if (row.A > 5) { output Y: kg = Sum(H.W); } else { output Z: kg = 0; }", "500 A; 502 W")]
    [InlineData("output Y: kg when (row.A > 5) = Sum(H.W);", "500 A; 502 W")]
    [InlineData("output Y: kg = Count(E);", "503 ")]
    public async Task A_step_records_all_it_rests_on(string body, string expected)
        => Assert.Equal(expected, DependenciesOf(await RunAsync(body)));

    /// <summary>What a library worked out counts for whoever takes its value, also the second time.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-dependencies")]
    public async Task A_value_of_a_library_counts_with_all_it_rests_on()
    {
        var output = await RunAsync(
            "var x = Common.q;\noutput Y: kg = Common.q > 1 ? Sum(H.W) : 0;", "import Common;\n", ("Common", "var q = row.A * row.B;"));

        Assert.Equal("500 A,B; 502 W", DependenciesOf(output));
    }

    /// <summary>The record says so in every step of this kind, whatever the condition gave.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData("var a = row.A;\noutput Y: kg = a > 5 ? Sum(H.W) : 1;")]
    [InlineData("var a = row.A;\noutput Y: kg = a > 9 ? Sum(H.W) : 1;")]
    public async Task Every_step_with_a_read_in_a_condition_has_the_record(string body)
        => Assert.StartsWith("500 A", DependenciesOf(await RunAsync(body)), StringComparison.Ordinal);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData("output Y: kg = row.A * 2;")]
    [InlineData("output Y: kg = row.A > 5 ? row.B : row.C;")]
    public async Task A_step_of_plain_inputs_records_nothing_more(string body)
        => Assert.Equal(string.Empty, DependenciesOf(await RunAsync(body)));

    /// <summary>The inputs read by their code keep their order, whichever month was asked for.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData("output Y: kg = row.P[2] + row.B + row.P_M02;")]
    [InlineData("output Y: kg = row.P[3] + row.B + row.P_M02;")]
    public async Task The_inputs_read_by_their_code_keep_their_order(string body)
    {
        using var json = Detail(await RunAsync(body));

        Assert.Equal("B,P_M02", string.Join(',', json.RootElement.GetProperty("inputs").EnumerateArray()
            .Where(i => !i.TryGetProperty("shownOnly", out _))
            .Select(i => i.GetProperty("code").GetString())));
    }

    private static async Task<CalculationOutput> RunAsync(string body, string imports = "", params (string Code, string Text)[] libraries)
    {
        var stand = new ScriptStand(
            imports + "rows from T1;\ntable G = T2;\ntable H = T3;\ntable E = T4;\n" + body, NumericMode.Strict);
        foreach (var (code, text) in libraries)
        {
            stand.WithLibrary(code, 8001, text);
        }

        stand.AddTable("T1").Column("K", CellDataType.String).Column("A").Column("B").Column("C").Column("M").Column("P_M02", month: 2).Column("P_M03", month: 3)
            .Row("R1", ("K", "a"), ("A", 7m), ("B", 3m), ("C", 4m), ("M", 2m), ("P_M02", 9m), ("P_M03", 8m));
        stand.AddTable("T2").Column("K", CellDataType.String).Column("V").Column("V_M02", month: 2)
            .Row("G1", ("K", "a"), ("V", 10m), ("V_M02", 5m));
        stand.AddTable("T3").Column("W").Row("H1", ("W", 10m));
        stand.AddTable("T4").Column("W");
        return (await stand.RunAsync("R1")).Output;
    }

    private static JsonDocument Detail(CalculationOutput output)
        => JsonDocument.Parse(output.Trace.First(s => s.StepCode == "Y" && s.Detail is not null).Detail!);

    private static string DependenciesOf(CalculationOutput output)
    {
        using var json = Detail(output);
        return json.RootElement.TryGetProperty("depends", out var depends) && depends.ValueKind == JsonValueKind.Array
            ? string.Join("; ", depends.EnumerateArray()
                .Select(d => d.GetProperty("table").GetInt64() + " "
                             + string.Join(',', d.GetProperty("columns").EnumerateArray().Select(c => c.GetString()))))
            : string.Empty;
    }
}
