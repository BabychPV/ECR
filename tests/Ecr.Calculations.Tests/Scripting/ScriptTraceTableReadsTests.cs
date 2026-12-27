// tests/Ecr.Calculations.Tests/Scripting/ScriptTraceTableReadsTests.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// What a step reads from another table is told in one entry per read: the table, the columns, how many rows and what the formula got. A single
/// row is named, never a list of rows.
/// </summary>
public sealed class ScriptTraceTableReadsTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    [InlineData("output Y: kg = Sum(G.V where G.K == row.K);", "501 V if K: 2 rows = 6")]
    [InlineData("output Y: kg = Sum(G.V);", "501 V if : 4 rows = 23")]
    [InlineData("output Y: kg = Sum(G.V * G.F);", "501 V,F if : 4 rows = 8")]
    [InlineData("output Y: kg = Sum(G.V[2] where G.K == row.K);", "501 V_M02 if K: 2 rows = 11")]
    [InlineData("var m = 1;\noutput Y: kg = Sum(G.V[m + 1] where G.K == \"none\");", "501 V_M02 if K: 0 rows = 0")]
    [InlineData("output Y: kg = First(G.V where G.K == \"b\");", "501 V if K: 1 rows, row G3 = 10 kg")]
    [InlineData("output Y: kg = First(G.V[2] where G.K == \"b\");", "501 V_M02 if K: 1 rows, row G3 = 7 t")]
    [InlineData("output Y: kg = Count(G where G.K == row.K);", "501  if K: 2 rows = 2")]
    [InlineData("output Y: kg = Any(G where G.K == \"b\") ? 1 : 0;", "501  if K: 1 rows = true")]
    [InlineData(
        "output Y: kg = Sum(G.V where G.K == row.K) + Max(G.V);", "501 V if K: 2 rows = 6; 501 V if : 4 rows = 10")]
    public async Task A_step_names_each_read_of_another_table_once(string body, string expected)
    {
        var output = await Stand(body).RunAsync("R1");

        Assert.Equal(expected, ReadsOf(output.Output, "Y"));
    }

    /// <summary>A read inside another one is done for every row. It stays one entry; answers that differ give no single value.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    public async Task A_read_repeated_for_every_row_is_one_entry()
    {
        var output = await Stand("output Y: kg = Sum(G.V where Count(H where H.W == G.V) == 1);").RunAsync("R1");

        Assert.Equal(10m, ScriptStand.Value(output.Output, "Y"));
        Assert.Equal("502  if W: 4 times; 501 V if V: 1 rows, row G3 = 10 kg", ReadsOf(output.Output, "Y"));
    }

    /// <summary>The record of a step has a limit, and says that more was left out.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    [InlineData(20, 20, false)]
    [InlineData(21, 20, true)]
    public async Task A_step_with_very_many_reads_says_that_more_was_left_out(int reads, int kept, bool leftOut)
    {
        var output = await Stand($"output Y: kg = {string.Join(" + ", Enumerable.Repeat("Count(G)", reads))};").RunAsync("R1");

        Assert.Equal(reads * 4m, ScriptStand.Value(output.Output, "Y"));
        using var json = Detail(output.Output, "Y");
        Assert.Equal(kept, json.RootElement.TryGetProperty("reads", out var list) ? list.GetArrayLength() : 0);
        Assert.Equal(leftOut, json.RootElement.TryGetProperty("readsLeftOut", out var more) && more.GetBoolean());
    }

    /// <summary>One name in the script may stand for tables of several sheets: the step names those that were read.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    [InlineData("output Y: kg = Sum(G.V);", "501+502 V if : 2 rows = 5")]
    [InlineData("output Y: kg = First(G.V where G.K == \"b\");", "502 V if K: 1 rows, row H1 = 3")]
    [InlineData("output Y: kg = Count(G where G.K == \"none\");", "501+502  if K: 0 rows = 0")]
    public async Task A_read_names_the_tables_it_went_over(string body, string expected)
    {
        var stand = new ScriptStand("rows from T1;\ntable G = T2;\n" + body, NumericMode.Strict);
        stand.AddTable("T1").Column("A").Row("R1", ("A", 1m));
        stand.AddTable("T2").Column("K", CellDataType.String).Column("V").Row("G1", ("K", "a"), ("V", 2m));
        stand.AddTable("T2").Column("K", CellDataType.String).Column("V").Row("H1", ("K", "b"), ("V", 3m));

        Assert.Equal(expected, ReadsOf((await stand.RunAsync("R1")).Output, "Y"));
    }

    /// <summary>What a value in between read belongs to its own step.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    public async Task A_read_belongs_to_the_step_that_did_it()
    {
        var output = await Stand("var a = Sum(G.V);\noutput Y: kg = a * 2;").RunAsync("R1");

        Assert.Equal("501 V if : 4 rows = 23", ReadsOf(output.Output, "a"));
        Assert.Equal(string.Empty, ReadsOf(output.Output, "Y"));
    }

    private static ScriptStand Stand(string body)
    {
        var stand = new ScriptStand("rows from T1;\ntable G = T2;\ntable H = T3;\n" + body, NumericMode.Strict);
        stand.AddTable("T1").Column("K", CellDataType.String).Row("R1", ("K", "a"));
        stand.AddTable("T2").Column("K", CellDataType.String).Column("V", unitId: 1).Column("F").Column("V_M02", month: 2, unitId: 2)
            .Row("G1", ("K", "a"), ("V", 1m), ("F", 1m), ("V_M02", 5m))
            .Row("G2", ("K", "a"), ("V", 5m), ("F", 0m), ("V_M02", 6m))
            .Row("G3", ("K", "b"), ("V", 10m), ("F", 0m), ("V_M02", 7m))
            .Row("G4", ("K", "c"), ("V", 7m), ("F", 1m), ("V_M02", 8m));
        stand.AddTable("T3").Column("W").Row("H1", ("W", 10m));
        return stand;
    }

    private static JsonDocument Detail(CalculationOutput output, string step)
        => JsonDocument.Parse(output.Trace.First(s => s.StepCode == step && s.Detail is not null).Detail!);

    private static string ReadsOf(CalculationOutput output, string step)
    {
        using var json = Detail(output, step);
        return json.RootElement.TryGetProperty("reads", out var reads)
            ? string.Join("; ", reads.EnumerateArray().Select(Told))
            : string.Empty;
    }

    private static string Told(JsonElement read)
    {
        string Names(string part) => string.Join(',', read.GetProperty(part).EnumerateArray().Select(c => c.GetString()));
        var what = $"{string.Join('+', read.GetProperty("tables").EnumerateArray().Select(t => t.GetInt64()))} {Names("columns")} if {Names("conditions")}:";
        if (read.GetProperty("times").GetInt32() is > 1 and var times)
        {
            return $"{what} {times} times";
        }

        var row = read.GetProperty("row").GetString() is { } key ? $", row {key}" : string.Empty;
        var unit = read.GetProperty("unit").GetString() is { } code ? $" {code}" : string.Empty;
        return $"{what} {read.GetProperty("rows").GetInt32()} rows{row} = {read.GetProperty("value").GetString()}{unit}";
    }
}
