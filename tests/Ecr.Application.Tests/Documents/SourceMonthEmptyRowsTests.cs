// tests/Ecr.Application.Tests/Documents/SourceMonthEmptyRowsTests.cs
using Ecr.Application.Documents;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// land-gas-silent-zero: рядки, пораховані на місяці потоку без складу газу (doc 100: котел 85 000 Sm3 Fuel Gas
/// (Internal), листопад 2026 — усі речовини 0 без проблеми). Законний нуль — не проблема.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class SourceMonthEmptyRowsTests
{
    private const string Internal = "Fuel Gas (Internal) - Топливный газ (Внутренний)";
    private const string FuelHmb = "Fuel gas (HMB) - Топливный газ (МТБ)";

    private static readonly KeyValuePair<string, string>[] Streams =
    [
        new(Internal, "FG_Internal"),
        new(FuelHmb, "FG_HMB"),
        new("Makat Gas - Макатский газ", "FG_Makat"),
    ];

    [Fact]
    public void Газовий_рядок_на_порожньому_складі_названо_з_потоком()
    {
        var found = Assert.Single(Match([Row([null, "INV-B12-003", Internal], [85000m, 700m])], "FG_Internal"));

        Assert.Equal((7L, "row"), (found.TableInstanceId, found.RowKey));
        Assert.Equal(["FG_Internal"], found.Streams);
    }

    [Fact]
    public void Потік_зі_складом_не_проблема()
        => Assert.Empty(Match([Row([Internal], [85000m])], "FG_HMB", "FG_Makat"));

    [Fact]
    public void Без_порожніх_потоків_нічого()
        => Assert.Empty(Match([Row([Internal], [85000m])]));

    [Theory]
    [InlineData("Diesel - Дизель")]
    [InlineData("Gasoline - Бензин")]
    [InlineData("452")]
    [InlineData("   ")]
    public void Рідке_паливо_й_текст_поза_словником_не_проблема(string text)
        => Assert.Empty(Match([Row([text, null], [9.6m])], "FG_Internal", "FG_HMB", "FG_Makat"));

    [Fact]
    public void Введено_лише_нулі_газ_не_спалювали_не_проблема()
        => Assert.Empty(Match([Row([Internal], [0m, 0m])], "FG_Internal"));

    [Fact]
    public void Хоч_одне_ненульове_введене_число_проблема()
        => Assert.Single(Match([Row([Internal], [0m, 700m])], "FG_Internal"));

    [Fact]
    public void Нічого_не_введено_але_результат_є_проблема()
        => Assert.Single(Match([Row([FuelHmb], [])], "FG_HMB")); // doc 96 LTD-A36: лише склад і константи.

    [Fact]
    public void Рядок_без_результату_не_проблема()
        => Assert.Empty(Match([Row([Internal], [85000m], hasResult: false)], "FG_Internal"));

    [Theory]
    [InlineData("fuel gas (internal) - топливный газ (внутренний)")]
    [InlineData("  Fuel  Gas (Internal) - Топливный газ (Внутренний) ")]
    public void Текст_за_канонічним_ключем_довідника(string text)
        => Assert.Single(Match([Row([text], [1m])], "fg_internal"));

    [Fact]
    public void Кілька_потоків_рядка_лише_порожні_без_повторів_за_алфавітом()
    {
        var found = Assert.Single(Match(
            [Row(["Makat Gas - Макатский газ", Internal, FuelHmb, FuelHmb], [1m])], "FG_Makat", "FG_HMB"));

        Assert.Equal(["FG_HMB", "FG_Makat"], found.Streams);
    }

    [Fact]
    public void Порядок_рядків_входу_збережено()
        => Assert.Equal(
            ["b", "a"],
            Match([Row([Internal], [1m], key: "b"), Row(["452"], [1m], key: "x"), Row([Internal], [1m], key: "a")], "FG_Internal")
                .Select(r => r.RowKey));

    private static IReadOnlyList<SourceMonthEmptyRow> Match(
        IReadOnlyList<SourceMonthConsumerRow> rows, params string[] emptyStreams)
        => SourceMonthEmptyRows.Match(rows, Streams, emptyStreams);

    private static SourceMonthConsumerRow Row(
        IReadOnlyCollection<string?> texts, IReadOnlyCollection<decimal> entered, bool hasResult = true, string key = "row")
        => new(7, key, texts, entered, hasResult);
}
