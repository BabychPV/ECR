// tests/Ecr.Architecture.Tests/LandC0707CategoryRuleSourcesTests.cs
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// LAND-5094, діагноз Е: правило категорії ECW_C07_07 живе у двох місцях - файл
/// <c>af-land-category-rules.json</c> (етап LandParity нової версії) і змінна <c>Category</c> у <c>script/ECW_C07_07-V1.ecrs</c>
/// (перший імпорт збирача, ECR Script). Обидва мають гілки Kerosene (Jet fuel/Avgas/Kerosene, Solvent/Kerosene) за старим
/// <c>ECW_C07_07.cs:104-114</c>, а імена записів у файлі дослівно збігаються з довідником LAND_OTHER_TANKFARM моделі.
/// </summary>
/// <remarks>
/// Мутаційні докази (лише цей клас): прибрати у файлі правил порівняння 'Solvent/Kerosene - …' - червоніє
/// <see cref="Правило_у_файлі_має_гілку_Kerosene_для_обох_записів_і_імена_є_у_довіднику"/>; прибрати гілку 'Solvent/Kerosene'
/// у <c>script/ECW_C07_07-V1.ecrs</c> - червоніє <see cref="Script_текст_збирача_має_гілку_Kerosene_для_C07_07"/>.
/// </remarks>
public sealed class LandC0707CategoryRuleSourcesTests
{
    private static readonly string Dir = Path.Combine(
        SourceTree.Root, "docs", "delivery", "reference-data", "land-template");

    private static string RuleExpression()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "af-land-category-rules.json")));

        return doc.RootElement.GetProperty("rules").EnumerateArray()
            .Single(r => r.GetProperty("methodology").GetString() == "ECW_C07_07")
            .GetProperty("expression").GetString()!;
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Правило_у_файлі_має_гілку_Kerosene_для_обох_записів_і_імена_є_у_довіднику()
    {
        var expression = RuleExpression();
        var literals = Regex.Matches(expression, @"'NAME'\) = '([^']+)'").Select(m => m.Groups[1].Value).ToList();

        using var model = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "land-template.model.json")));
        var tankFarm = model.RootElement.GetProperty("registries").EnumerateArray()
            .Single(r => r.GetProperty("code").GetString() == "LAND_OTHER_TANKFARM")
            .GetProperty("entries").EnumerateArray()
            .ToDictionary(e => e.GetProperty("code").GetString()!, e => e.GetProperty("name").GetString()!);

        var jet = tankFarm["JETFUELAVGASKEROSENE"];
        var solvent = tankFarm["SOLVENTKEROSENE"];

        Assert.Contains(jet, literals);
        Assert.Contains(solvent, literals);
        Assert.Contains("'Kerosene'", expression, StringComparison.Ordinal);
        // Усі літерали, крім дормантного 'Fuel oil' (запису в довіднику немає), - записи довідника.
        var names = tankFarm.Values.ToHashSet(StringComparer.Ordinal);
        Assert.All(literals.Where(l => !l.StartsWith("Fuel oil - ", StringComparison.Ordinal)),
            l => Assert.Contains(l, names));
        Assert.Contains("'Fuel'", expression, StringComparison.Ordinal);
        Assert.Equal(["Land_TypeStorMaterial"],
            Regex.Matches(expression, "@([A-Za-z_][A-Za-z0-9_]*)").Select(m => m.Groups[1].Value).Distinct().ToArray());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Script_текст_збирача_має_гілку_Kerosene_для_C07_07()
    {
        // ✎ integ-ms-builders-script (P-1124-1): перший імпорт Land - ECR Script; правило категорії $CAT збирача стало
        // змінною Category у тексті ECW_C07_07 (convert, паритет доведено), тож гілка Kerosene перевіряється там.
        var text = File.ReadAllText(Path.Combine(Dir, "script", "ECW_C07_07-V1.ecrs"));
        var line = text.Split('\n').Single(l => l.StartsWith("var Category = ", StringComparison.Ordinal));

        using var model = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "land-template.model.json")));
        var tankFarm = model.RootElement.GetProperty("registries").EnumerateArray()
            .Single(r => r.GetProperty("code").GetString() == "LAND_OTHER_TANKFARM")
            .GetProperty("entries").EnumerateArray()
            .ToDictionary(e => e.GetProperty("code").GetString()!, e => e.GetProperty("name").GetString()!);
        var compare = "REGFIELD(key(row.Land_TypeStorMaterial), \"NAME\") == ";
        var kerosene = compare + "\"" + tankFarm["JETFUELAVGASKEROSENE"] + "\" || "
            + compare + "\"" + tankFarm["SOLVENTKEROSENE"] + "\" ? \"Kerosene\"";

        Assert.Contains(kerosene, line, StringComparison.Ordinal);
        foreach (var branch in new[] { "Diesel", "Gasoline", "Base", "Recovered" })
        {
            Assert.Contains("? \"" + branch + "\"", line, StringComparison.Ordinal);
        }
    }
}
