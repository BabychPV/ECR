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

    /// <summary>
    /// ✎ D3 (all1217): права й формати комірок у компактній формі — групами за індексами рядків і колонок; розгорнуті
    /// назад, це ТІ САМІ мапи (кожна відмова на своїй комірці, жодної зайвої чи загубленої). Ключ, що не розкладається на
    /// рядок і колонку зрізу, лишається в мапі зрізу. Мутації: загубити групу / зсунути індекс рядка / не лишити
    /// нерозкладний ключ → червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Права_й_формати_групами_розгортаються_в_ті_самі_мапи()
    {
        var rows = new[]
        {
            new RowDto("r:1", 0, "Data", null, "v1", new Dictionary<string, object?> { ["A"] = 1m }),
            new RowDto("r2", 0, "Data", null, "v2", new Dictionary<string, object?> { ["B"] = 2m }),
            new RowDto("r3", 0, "Data", null, "v3", new Dictionary<string, object?>()),
        };
        var green = new Ecr.Application.Templates.CellFormatDto("#00FF00", null, false);
        var bold = new Ecr.Application.Templates.CellFormatDto(null, null, true);
        var permissions = new Dictionary<string, string>
        {
            ["r:1:C"] = "CalculatedCell",
            ["r3:C"] = "CalculatedCell",
            ["r2:A"] = "ColumnReadOnly",
            ["r3:A"] = "PeriodClosed",
            ["ghost:A"] = "CalculatedCell",
        };
        var formats = new Dictionary<string, Ecr.Application.Templates.CellFormatDto>
        {
            ["r:1:A"] = green, ["r2:A"] = green, ["r3:A"] = green, ["r2:B"] = bold,
        };
        var slice = new TableSliceDto(55, 202_601, [], rows, permissions, new Dictionary<string, string>(), formats);

        var compact = CompactTableSliceDto.From(slice);

        Assert.Equal(permissions, Expand(compact, compact.Permissions?.Values, compact.Permissions?.Groups, compact.Slice.CellPermissions));
        Assert.Equal(formats, Expand(compact, compact.Formats?.Values, compact.Formats?.Groups, compact.Slice.CellFormats));
        Assert.Equal(["ghost:A"], compact.Slice.CellPermissions.Keys);   // рядка немає в зрізі — лишається ключем
        Assert.Empty(compact.Slice.CellFormats!);
        Assert.Equal(["CalculatedCell", "ColumnReadOnly", "PeriodClosed"], compact.Permissions!.Values.Order());
        Assert.Equal([green, bold], compact.Formats!.Values);
        Assert.Contains("C", compact.CellColumns);   // колонку лише з правами дописано до кодів

        var json = JsonSerializer.Serialize(compact, Web);
        Assert.DoesNotContain("r3:C", json, StringComparison.Ordinal);

        // Порожні мапи — без груп, мапи зрізу порожні (клієнт: немає запису = немає відмови).
        var empty = CompactTableSliceDto.From(slice with { CellPermissions = new Dictionary<string, string>(), CellFormats = null });
        Assert.Null(empty.Permissions);
        Assert.Null(empty.Formats);
        Assert.Empty(empty.Slice.CellPermissions);
    }

    private static Dictionary<string, T> Expand<T>(
        CompactTableSliceDto compact,
        IReadOnlyList<T>? values,
        IReadOnlyList<CompactCellGroupDto>? groups,
        IReadOnlyDictionary<string, T>? rest)
    {
        var result = new Dictionary<string, T>(rest ?? new Dictionary<string, T>(), StringComparer.Ordinal);
        foreach (var group in groups ?? [])
        {
            foreach (var row in group.Rows)
            {
                result.Add($"{compact.Rows[row].RowKey}:{compact.CellColumns[group.Column]}", values![group.Value]);
            }
        }

        return result;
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
