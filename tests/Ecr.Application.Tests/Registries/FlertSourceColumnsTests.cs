// tests/Ecr.Application.Tests/Registries/FlertSourceColumnsTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// no-hardcode-sources AC-3: відповідність «колонка джерела складу → поле дзеркала / компонент» — налаштування, а не код.
/// Порожні ключі — рівно типова форма (паритет); нова колонка компонента й інше ім'я колонки — без коду.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) <c>From</c> ігнорує <see cref="FlertSourceColumns.ComponentColumnsKey"/> →
/// <c>Нова_колонка_компонента_з_налаштування_дає_рядок_складу_без_коду</c> червоний; (2) <c>Map</c> не застосовує
/// <c>ExpectedName</c> → <c>Інше_імя_колонки_джерела_перейменовується_налаштуванням</c> червоний.
/// </remarks>
public sealed class FlertSourceColumnsTests
{
    private static readonly DateTime Since2022 = new(2022, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    [Trait("Acceptance", "AC-3")]
    public void Порожні_ключі_дають_типову_форму_як_до_AC3()
    {
        var columns = FlertSourceColumns.From(_ => null);

        Assert.Same(FlertSourceColumns.Default, columns);
        Assert.Equal(FlertCompositionSchema.Components, columns.Components);
        Assert.Equal(FlertCompositionSchema.MappedColumns, columns.MappedColumns);
        Assert.Same(FlertSourceColumns.Default, FlertSourceColumns.From(_ => " "));
    }

    [Fact]
    [Trait("Acceptance", "AC-3")]
    public void Нова_колонка_компонента_з_налаштування_дає_рядок_складу_без_коду()
    {
        var plain = FlertCompositionMapping.Map(Table(["Argon"], new() { ["Methane"] = 90m, ["Argon"] = 10m }));
        Assert.DoesNotContain(plain.Rows, r => r.Component == "Argon");
        Assert.Contains(plain.Issues, i => i.Kind == FlertCompositionMapping.UnknownColumn && i.Subject == "Argon");

        var columns = FlertSourceColumns.From(Read(FlertSourceColumns.ComponentColumnsKey, "Argon, Xenon_Col=XENON"));
        Assert.Contains("Argon", columns.Components);
        Assert.Contains("XENON", columns.Components);

        var mirror = FlertCompositionMapping.Map(
            Table(["Argon", "Xenon_Col"], new() { ["Methane"] = 85m, ["Argon"] = 10m, ["Xenon_Col"] = 5m }), columns);

        Assert.False(mirror.HasErrors);
        Assert.DoesNotContain(mirror.Issues, i => i.Kind == FlertCompositionMapping.UnknownColumn);
        Assert.Equal(10m, Assert.Single(mirror.Rows, r => r.Component == "Argon").MolPct);
        Assert.Equal(5m, Assert.Single(mirror.Rows, r => r.Component == "XENON").MolPct);
        Assert.Equal(100m, Assert.Single(mirror.Cases).MolPctSum);
    }

    [Fact]
    [Trait("Acceptance", "AC-3")]
    public void Наявна_колонка_може_вести_на_інший_код_компонента()
    {
        var columns = FlertSourceColumns.From(Read(FlertSourceColumns.ComponentColumnsKey, "Methanol=MEOH"));

        var mirror = FlertCompositionMapping.Map(Table([], new() { ["Methane"] = 99m, ["Methanol"] = 1m }), columns);

        Assert.Contains(mirror.Rows, r => r.Component == "MEOH" && r.MolPct == 1m);
        Assert.DoesNotContain(mirror.Rows, r => r.Component == "Methanol");
        Assert.Equal(FlertCompositionSchema.Components.Count, columns.Components.Count);
    }

    [Fact]
    [Trait("Acceptance", "AC-3")]
    public void Інше_імя_колонки_джерела_перейменовується_налаштуванням()
    {
        var table = Table([], new() { ["Methane"] = 100m }, rename: ("Stream_ID", "StreamKey"));

        var plain = FlertCompositionMapping.Map(table);
        Assert.True(plain.HasErrors);
        Assert.Contains(plain.Issues, i => i.Kind == FlertCompositionMapping.MissingColumn && i.Subject == "Stream_ID");

        var mirror = FlertCompositionMapping.Map(
            table, FlertSourceColumns.From(Read(FlertSourceColumns.ColumnRenamesKey, "StreamKey=Stream_ID")));

        Assert.False(mirror.HasErrors);
        Assert.Equal("S1", Assert.Single(mirror.Streams).Code);
        Assert.DoesNotContain(mirror.Issues, i => i.Kind == FlertCompositionMapping.UnknownColumn);
    }

    [Theory]
    [InlineData(FlertSourceColumns.ColumnRenamesKey, "A=NoSuchColumn")]
    [InlineData(FlertSourceColumns.ColumnRenamesKey, "OnlyLeft")]
    [InlineData(FlertSourceColumns.ComponentColumnsKey, "Bad Name=X")]
    [InlineData(FlertSourceColumns.ComponentColumnsKey, "Col=")]
    [Trait("Acceptance", "AC-3")]
    public void Хибне_налаштування_зрозуміла_відмова_з_іменем_ключа(string key, string value)
    {
        var error = Assert.Throws<ArgumentException>(() => FlertSourceColumns.From(Read(key, value)));
        Assert.Contains(key, error.Message, StringComparison.Ordinal);
    }

    private static Func<string, string?> Read(string key, string value) => k => k == key ? value : null;

    private static ExternalTable Table(
        string[] extraColumns, Dictionary<string, decimal> components, (string From, string To)? rename = null)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Stream_ID"] = 1,
            ["StreamNumber"] = "N1",
            ["Stream_Name"] = "Stream 1",
            ["isOnshore"] = true,
            ["isSour"] = false,
            ["streamHMB"] = null,
            ["excludeInListBox"] = false,
            ["StreamGroup"] = 1,
            ["isHMB"] = false,
            ["StreamType_ID"] = 10,
            ["StreamType"] = "Winter",
            ["RuleParse"] = null,
            ["GasComposition_ID"] = 100,
            ["GasComposition_ValidFrom"] = Since2022,
            ["GasComposition_ValidTo"] = null,
            ["Temperature"] = 20m,
            ["Density"] = null,
            ["Molecular_Weight"] = null,
            ["Z_CompressibilityFactor"] = null,
        };
        foreach (var (column, value) in components)
        {
            row[column] = value;
        }

        var columns = FlertCompositionSchema.StreamColumns
            .Concat(FlertCompositionSchema.CaseColumns)
            .Concat(FlertCompositionSchema.PropertyColumns)
            .Concat(FlertCompositionSchema.ComponentColumns.Select(c => c.Column))
            .Concat(extraColumns)
            .ToList();
        var values = columns.Select(c => row.TryGetValue(c, out var v) ? v : null).ToList();
        if (rename is { } r)
        {
            columns = [.. columns.Select(c => c == r.From ? r.To : c)];
        }

        return new ExternalTable(columns, [values], Truncated: false);
    }
}
