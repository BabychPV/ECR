using System.Globalization;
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

    private async Task<object?> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync();
    }
}
