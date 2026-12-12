using System.Text.Json;
using Ecr.Application.Documents.Dto;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// perf-doc93: компактний зріз — ТІ САМІ дані, що повний: кожна комірка (і явна порожнеча) на місці, відсутня лишається
/// відсутньою, десяткове — те саме число без хвостових нулів, типові поля рядка не їдуть. Мутація: пропускати null-комірки,
/// не нормалізувати десяткові чи писати типові поля → червоне.
/// </summary>
public sealed class CompactTableSliceDtoTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Згортання_зберігає_кожну_комірку_і_порядок_рядків()
    {
        var rows = new[]
        {
            new RowDto("r1", 0, "Data", null, "v1", new Dictionary<string, object?> { ["A"] = 6.0000000000000000m, ["B"] = null }),
            new RowDto("r2", 3, "Total", "Разом", "v2", new Dictionary<string, object?> { ["B"] = 0.0500m, ["C"] = "текст" }, IsOrphaned: true),
        };
        var slice = new TableSliceDto(55, 202_601, [], rows, new Dictionary<string, string>(), new Dictionary<string, string>());

        var compact = CompactTableSliceDto.From(slice);

        Assert.Empty(compact.Slice.Rows);
        Assert.Equal(["A", "B", "C"], compact.CellColumns);
        Assert.Equal(["r1", "r2"], compact.Rows.Select(r => r.RowKey));

        var first = compact.Rows[0].Cells;
        Assert.Equal(4, first.Count);
        Assert.Equal(0, first[0]);
        Assert.Equal("6", ((decimal)first[1]!).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1, first[2]);
        Assert.Null(first[3]);   // явна порожнеча лишається парою

        var second = compact.Rows[1].Cells;
        Assert.Equal(new object?[] { 1, 0.05m, 2, "текст" }, second);

        var json = JsonSerializer.Serialize(compact.Rows[0], Web);
        Assert.DoesNotContain("\"o\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"x\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"l\"", json, StringComparison.Ordinal);
        var json2 = JsonSerializer.Serialize(compact.Rows[1], Web);
        Assert.Contains("\"o\":3", json2, StringComparison.Ordinal);
        Assert.Contains("\"x\":true", json2, StringComparison.Ordinal);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData("6.0000000000000000", "6")]
    [InlineData("0.0500000000000000", "0.05")]
    [InlineData("-12.3400", "-12.34")]
    [InlineData("0.0000000000000000", "0")]
    [InlineData("1234567890.1234567890000000", "1234567890.123456789")]
    public void Нормалізація_не_змінює_числа(string raw, string expected)
    {
        var value = decimal.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
        var normalized = CompactTableSliceDto.Normalize(value);
        Assert.Equal(value, normalized);
        Assert.Equal(expected, normalized.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
