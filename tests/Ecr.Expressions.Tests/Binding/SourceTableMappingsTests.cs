using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Binding;

/// <summary>
/// ✎ no-hardcode PR5 (координатор 15.12, варіант b): «текст → таблиця джерела» з AST аргументу таблиці <c>DOCVALUE</c> — без
/// словника й пар у коді. Коди синтетичні; паритет — на моделі Land з репозиторію (синтетичний пакет).
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): без пари з умови — червоні тести умови й паритет; без позначки неоднозначності для гілки
/// «інакше» — червоний тест літералу «інакше».
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Directive", "no-hardcode-templates")]
public sealed class SourceTableMappingsTests
{
    private static SourceTableMapping Of(string expression, ExpressionDialect dialect = ExpressionDialect.Methodology)
        => SourceTableMappings.Of([Expr.Parse(expression, dialect).Expression!.Root]);

    [Theory]
    [InlineData("DOCVALUE('SRC', if(@S = 'Gas A', 'T_A', @S), 'X')")]
    [InlineData("DOCVALUE('SRC', if('Gas A' = @S, 'T_A', @S), 'X')")]
    [InlineData("DOCVALUE('SRC', @S = 'Gas A' ? 'T_A' : @S, 'X')")]
    public void Умова_рівності_дає_пару_текст_таблиця(string expression)
    {
        var mapping = Of(expression);

        Assert.Equal([KeyValuePair.Create("Gas A", "T_A")], mapping.Pairs);
        Assert.Empty(mapping.Registries);
        Assert.False(mapping.Ambiguous);
    }

    [Fact]
    public void Довідник_у_гілці_умови_дає_R_і_F_і_пару()
    {
        var mapping = Of("DOCVALUE('SRC', if(@S = 'Gas A', 'T_A', REGFIELD(REGFIND('STREAM_R', @S), 'TBL')), 'X')");

        Assert.Equal([KeyValuePair.Create("Gas A", "T_A")], mapping.Pairs);
        Assert.Equal([new SourceRegistryField("STREAM_R", "TBL")], mapping.Registries);
        Assert.False(mapping.Ambiguous);
    }

    [Fact]
    public void Вкладені_умови_дають_усі_пари()
        => Assert.Equal(
            [KeyValuePair.Create("Gas A", "T_A"), KeyValuePair.Create("Gas B", "T_B")],
            Of("DOCVALUE('SRC', if(@S = 'Gas A', 'T_A', if(@S = 'Gas B', 'T_B', @S)), 'X')").Pairs);

    [Theory]
    [InlineData("DOCVALUE('SRC', 'T_A', 'X')")]
    [InlineData("DOCVALUE('SRC', @S, 'X')")]
    public void Літерал_чи_посилання_без_умови_не_пара_і_не_неоднозначність(string expression)
    {
        var mapping = Of(expression);

        Assert.Empty(mapping.Pairs);
        Assert.False(mapping.Ambiguous);
    }

    /// <summary>Таблицю обирає умова, з якої текст не виводиться, — неоднозначно (викликач називає проблему).</summary>
    [Theory]
    [InlineData("DOCVALUE('SRC', if(@S <> 'Diesel', 'T_A', @S), 'X')")]
    [InlineData("DOCVALUE('SRC', if(@S = 'Gas A' OR @S = 'Gas B', 'T_A', @S), 'X')")]
    [InlineData("DOCVALUE('SRC', if(@S = 'Gas A', 'T_A', 'T_B'), 'X')")]
    [InlineData("DOCVALUE('SRC', if(@S = 'Gas A', @S, 'T_B'), 'X')")]
    public void Неоднозначна_умова_позначена(string expression)
        => Assert.True(Of(expression).Ambiguous);

    /// <summary>
    /// Паритет: на моделі Land (усі вирази з <c>DOCVALUE</c>) виведене з AST дорівнює колишнім парам коду —
    /// словник потоків (TEXT → PREFIX), шість таблиць джерела як є і «Fuel gas» → FG_Internal.
    /// </summary>
    [Fact]
    public void Паритет_зі_старими_парами_на_моделі_Land()
    {
        using var model = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            RepositoryRoot(), "docs", "delivery", "reference-data", "land-template", "land-template.model.json")));
        string[] sourceTables = ["FG_Makat", "FG_HMB", "LPG_HMB", "FG_Export", "FG_Internal", "LPG_Internal"];
        var registries = model.RootElement.GetProperty("registries").EnumerateArray()
            .ToDictionary(r => r.GetProperty("code").GetString()!, r => r);

        var roots = Strings(model.RootElement)
            .Where(t => t.Contains("DOCVALUE(", StringComparison.OrdinalIgnoreCase))
            .Select(t => Expr.Parse(t, ExpressionDialect.Methodology).Expression?.Root
                         ?? Expr.Parse(t, ExpressionDialect.Template).Expression?.Root)
            .ToList();
        Assert.True(roots.Count(r => r is not null) > 10, "вирази DOCVALUE моделі не розібрано");
        var mapping = SourceTableMappings.Of(roots);

        var derived = mapping.Registries
            .SelectMany(r =>
            {
                var registry = registries[r.Registry];
                var key = Assert.Single(Assert.Single(registry.GetProperty("keys").EnumerateArray()).GetProperty("fields").EnumerateArray()).GetString()!;
                return registry.GetProperty("entries").EnumerateArray().Select(e => KeyValuePair.Create(
                    e.GetProperty("fields").GetProperty(key).GetString()!, e.GetProperty("fields").GetProperty(r.Field).GetString()!));
            })
            .Concat(sourceTables.Select(t => KeyValuePair.Create(t, t)))
            .Concat(mapping.Pairs)
            .ToList();
        var stream = registries["LAND_HSE400_STREAM"].GetProperty("entries").EnumerateArray()
            .Select(e => KeyValuePair.Create(
                e.GetProperty("fields").GetProperty("TEXT").GetString()!, e.GetProperty("fields").GetProperty("PREFIX").GetString()!));
        List<KeyValuePair<string, string>> old =
        [
            .. stream,
            .. sourceTables.Select(t => KeyValuePair.Create(t, t)),
            KeyValuePair.Create("Fuel gas", "FG_Internal"),
        ];

        Assert.False(mapping.Ambiguous);
        Assert.Equal(old, derived);
    }

    private static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Ecr.sln")))
        {
            root = root.Parent;
        }

        return root?.FullName ?? throw new InvalidOperationException("Не знайдено Ecr.sln від каталогу збірки вгору.");
    }

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        _ => [],
    };
}
