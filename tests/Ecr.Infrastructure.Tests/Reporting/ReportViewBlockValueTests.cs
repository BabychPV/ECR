using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// rpt-wide-view-row-size: very wide views carry their numbers in blocks (rpt.fn_ViewBlockPack) and take each out again (rpt.fn_ViewBlockRefs).
/// A number that goes in comes out as it was, an empty place comes out empty and never 0, and no place shows its neighbour's number -
/// whatever way of reading the bytes the views use.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class ReportViewBlockValueTests(SqlServerFixture sql)
{
    /// <summary>The largest and the smallest number a cell holds, the finest fraction, a real zero, and empty places first, last and in between.</summary>
    private static readonly string?[] Values =
    [
        null, "999999999999999999.9999999999999999", null, "-999999999999999999.9999999999999999", "0.0000000000000000", "0.0000000000000001",
        "-0.0000000000000001", null, null, "1.0000000000000000", "256.0000000000000000", "0.1234567890123456",
    ];

    [Theory]
    [Trait("Requirement", "rpt-wide-view-row-size")]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(50)]
    public async Task Every_number_comes_out_of_its_block_as_it_went_in(int size)
    {
        // Two blocks: the values start in the last places of the first one, so that both sides of the border are read.
        var first = size - 5;
        var rows = string.Join(", ", Values.Select((v, i) => $"({first + i}, CAST({(v is null ? "NULL" : "N'" + v + "'")} AS decimal(34, 16)))"));
        var pack = (string)(await ScalarAsync($"SELECT rpt.fn_ViewBlockPack(N'x.Slot', N'', N'x.ValueNumeric', {size})"))!;
        var places = Enumerable.Range(1, 2 * size).ToList();
        var reads = new List<string>();
        foreach (var place in places)
        {
            var read = (string)(await ScalarAsync($"SELECT rpt.fn_ViewBlockRefs(N'pc.v{place}', {place}, {size})"))!;
            Assert.DoesNotContain($"pc.v{place}", read, StringComparison.Ordinal);
            reads.Add($"CONVERT(nvarchar(60), {read})");
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {string.Join(", ", reads)}
              FROM (SELECT MAX(CASE WHEN k.B = 0 THEN k.P END) AS b0, MAX(CASE WHEN k.B = 1 THEN k.P END) AS b1
                      FROM (SELECT (x.Slot - 1) / {size} AS B, {pack} AS P
                              FROM (VALUES {rows}) AS x (Slot, ValueNumeric) GROUP BY (x.Slot - 1) / {size}) AS k) AS pc
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var wrong = new List<string>();
        foreach (var place in places)
        {
            var expected = place >= first && place < first + Values.Length ? Values[place - first] : null;
            var actual = await reader.IsDBNullAsync(place - 1) ? null : reader.GetString(place - 1);
            if (actual != expected)
            {
                wrong.Add(string.Create(CultureInfo.InvariantCulture, $"place {place}: {expected ?? "empty"} <> {actual ?? "empty"}"));
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>A month column asks three layers, each with its own block: the first one that has a number gives it, a zero is a number, and a layer with no row at all is no number.</summary>
    [Theory]
    [Trait("Requirement", "F211")]
    [InlineData("1.5", "2.5", "3.5", "1.5000000000000000")]
    [InlineData("0", "2.5", "3.5", "0.0000000000000000")]
    [InlineData(null, "-2.5", "3.5", "-2.5000000000000000")]
    [InlineData(null, "0", "3.5", "0.0000000000000000")]
    [InlineData(null, null, "3.5", "3.5000000000000000")]
    [InlineData("none", "none", "0", "0.0000000000000000")]
    [InlineData("none", null, null, null)]
    [InlineData("none", "none", "none", null)]
    public async Task The_first_layer_with_a_number_gives_it(string? own, string? owner, string? here, string? expected)
    {
        var actual = await ScalarAsync($"SELECT CONVERT(nvarchar(60), {await LayeredReadAsync()}) FROM {await LayersAsync(own, owner, here)}");

        Assert.Equal(expected, actual is DBNull ? null : (string?)actual);
    }

    /// <summary>
    /// The server makes a plan for every number of a wide view before it reads the first row. Each layer stands in it once: written in a way the
    /// server opens up into several copies, the copies were a quarter of the time the server needs to plan a view with 200 columns.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F211")]
    public async Task A_number_is_taken_out_of_each_layer_once()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET SHOWPLAN_XML ON";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"SELECT {await LayeredReadAsync()} AS v FROM {await LayersAsync("1", "2", "3")}";
        var plan = (string)(await command.ExecuteScalarAsync())!;
        command.CommandText = "SET SHOWPLAN_XML OFF";
        await command.ExecuteNonQueryAsync();

        Assert.Equal(3, Regex.Count(plan, "FunctionName=\"substring\""));
    }

    /// <summary>How the views read the month column in slot 3.</summary>
    private async Task<string> LayeredReadAsync()
        => (string)(await ScalarAsync("SELECT rpt.fn_ViewBlockRefs(N'COALESCE(sc.cv3, fam.v3, pc.v3)', 3, 10)"))!;

    /// <summary>The three layers with a block each; "none" - the layer has no row for it, no value - the place in the block is empty.</summary>
    private async Task<string> LayersAsync(params string?[] numbers)
    {
        var pack = (string)(await ScalarAsync("SELECT rpt.fn_ViewBlockPack(N'x.Slot', N'', N'x.ValueNumeric', 10)"))!;
        string Layer(string? number, string name)
            => $"""
                (SELECT MAX(CASE WHEN k.B = 0 THEN k.P END) AS b0
                   FROM (SELECT (x.Slot - 1) / 10 AS B, {pack} AS P
                           FROM (VALUES (2, CAST(77 AS decimal(34, 16))), (3, CAST({(number is null or "none" ? "NULL" : number)} AS decimal(34, 16))), (4, 88)) AS x (Slot, ValueNumeric)
                          WHERE {(number == "none" ? "1 = 0" : "1 = 1")} GROUP BY (x.Slot - 1) / 10) AS k) AS {name}
                """;
        return $"{Layer(numbers[0], "sc")} CROSS JOIN {Layer(numbers[1], "fam")} CROSS JOIN {Layer(numbers[2], "pc")}";
    }

    private async Task<object?> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync();
    }
}
