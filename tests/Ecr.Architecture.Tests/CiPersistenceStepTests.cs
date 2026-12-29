using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Кроки <c>Тести Infrastructure (Persistence 1/2/3)</c> (<c>server-part (core-persistence-1/2/3)</c>) не може
/// мовчки стати порожнім зеленим: простір імен у фільтрі <c>verify-all.ps1</c> і в сирцях збігається,
/// а тестів у ньому не менше порогу.
/// </summary>
/// <remarks>
/// ⛔ Фільтр <c>FullyQualifiedName~X</c>, що не відібрав жодного тесту, <c>dotnet test</c> вважає успіхом
/// (нуль тестів, код виходу 0). Перейменували простір імен <c>Ecr.Infrastructure.Tests.Persistence</c> —
/// кроки <c>core-persistence</c> зелені із нулем тестів, а крок «Тести .NET» тим часом виключає вже
/// неіснуючий простір і ганяє ВСЕ, що лишилось. Сторож читає сирці й текст скрипта, а не прогін:
/// так само, як <see cref="CiPipelineTests"/> і <see cref="ApiTestShardsTests"/>.
/// </remarks>
public sealed partial class CiPersistenceStepTests
{
    private const string PersistenceNamespace = "Ecr.Infrastructure.Tests.Persistence";

    /// <summary>Поріг кількості тестових методів (<c>[Fact]</c>/<c>[Theory]</c>) у просторі імен.</summary>
    /// <remarks>
    /// Станом на 2026-10-19: 926 атрибутів у 262 файлах (у журналі CI — 1078 тестів із розгорнутими
    /// теоріями). Поріг із запасом: падіння нижче означає, що тести переїхали з простору імен.
    /// Свідоме скорочення набору — знизити поріг тут окремим рядком із причиною.
    /// </remarks>
    private const int MinTestMethods = 700;

    private const int MinTestFiles = 150;

    [GeneratedRegex(@"\[(?:Fact|Theory)\b")]
    private static partial Regex TestAttribute();

    [GeneratedRegex(@"(?m)^\s*namespace\s+([A-Za-z0-9_.]+)")]
    private static partial Regex NamespaceDecl();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void У_просторі_імен_Persistence_достатньо_тестів_і_всі_у_ньому()
    {
        var dir = Path.Combine(SourceTree.Root, "tests", "Ecr.Infrastructure.Tests", "Persistence");
        Assert.True(Directory.Exists(dir), $"Немає каталогу {dir}: набір Persistence переїхав? Онови фільтри в verify-all.ps1 і цей сторож.");

        var sep = Path.DirectorySeparatorChar;
        var methods = 0;
        var files = 0;
        var outside = new List<string>();

        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{sep}obj{sep}", StringComparison.Ordinal) || file.Contains($"{sep}bin{sep}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            var count = TestAttribute().Count(text);
            if (count == 0)
            {
                continue;
            }

            methods += count;
            files++;

            // ⛔ Тест у каталозі Persistence, але в іншому просторі імен, не потрапив би під фільтр
            // `~Ecr.Infrastructure.Tests.Persistence.`: його ганяв би крок «Тести .NET», а не core-persistence-N.
            var ns = NamespaceDecl().Match(text).Groups[1].Value;
            if (ns != PersistenceNamespace && !ns.StartsWith(PersistenceNamespace + ".", StringComparison.Ordinal))
            {
                outside.Add($"{Path.GetRelativePath(dir, file)}: namespace {ns}");
            }
        }

        Assert.True(
            outside.Count == 0,
            $"Тести каталогу Persistence поза простором імен {PersistenceNamespace}: {string.Join("; ", outside)}. " +
            "Крок core-persistence їх не бере — виправ namespace або фільтри verify-all.ps1.");
        Assert.True(
            methods >= MinTestMethods && files >= MinTestFiles,
            $"У {PersistenceNamespace} лише {methods} тестових методів у {files} файлах (поріг {MinTestMethods}/{MinTestFiles}). " +
            "Перейменування чи переїзд тестів дає крок core-persistence із нулем тестів і зеленим кодом виходу.");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Фільтри_кроків_Persistence_і_Тести_NET_взаємні_заперечення_одного_простору_імен()
    {
        var script = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "verify-all.ps1"));

        var part1 = StepFilter(script, "Тести Infrastructure (Persistence 1)");
        var part2 = StepFilter(script, "Тести Infrastructure (Persistence 2)");
        var part3 = StepFilter(script, "Тести Infrastructure (Persistence 3)");
        var dotnet = StepFilter(script, "Тести .NET");

        // Крок Persistence бере РІВНО простір імен із крапкою наприкінці (щоб не зачепити сусідній `PersistenceX`) —
        // і без винятків: D16 повернув сторож розміру `TestDatabaseSizeTests` у базу, яку він стереже.
        // ✎ 2026-12-06 (b48): два кроки. Частина 1 — `(~NS.A|~NS.B|…)`; частина 2 — `~NS.` і ті самі префікси із запереченням:
        // точне доповнення, тож клас Persistence потрапляє рівно в одну частину. Повноту за іменами класів стереже CiCoreShardsTests.
        var p1 = part1.Trim('(', ')').Split('|');
        Assert.True(p1.Length >= 2 && p1.All(c => Regex.IsMatch(c, $@"^FullyQualifiedName~{Regex.Escape(PersistenceNamespace)}\.[A-Za-z]$")),
            $"Частина 1 має бути об'єднанням префіксів `~{PersistenceNamespace}.<літера>`: {part1}");
        // 2026-12-29: part 3 is a union of prefixes too, none of them in part 1; part 2 excludes those of both.
        var p3 = part3.Trim('(', ')').Split('|');
        Assert.True(p3.All(c => Regex.IsMatch(c, $@"^FullyQualifiedName~{Regex.Escape(PersistenceNamespace)}\.[A-Za-z]$")),
            $"Part 3 has to be a union of prefixes `~{PersistenceNamespace}.<letter>`: {part3}");
        Assert.Empty(p1.Intersect(p3, StringComparer.Ordinal));
        var p2 = part2.Split('&');
        Assert.Equal($"FullyQualifiedName~{PersistenceNamespace}.", p2[0]);
        Assert.Equal(
            p1.Concat(p3).Select(c => c.Replace("FullyQualifiedName~", "FullyQualifiedName!~", StringComparison.Ordinal)).OrderBy(x => x, StringComparer.Ordinal),
            p2.Skip(1).OrderBy(x => x, StringComparer.Ordinal));

        // Крок «Тести .NET» = усе, крім Persistence: `!~X` проти `~X` того самого простору, інакше тест дублюється
        // або випадає. Жодного `|`-винятку, що повертав би клас Persistence у core.
        Assert.DoesNotContain('|', dotnet);
        Assert.Contains($"FullyQualifiedName!~{PersistenceNamespace}.", dotnet.Split('&'));
    }

    /// <summary>
    /// D16: сторож розміру тестової бази стоїть у просторі імен Persistence, тож іде кроком <c>core-persistence</c> —
    /// тим, де живуть великі заливки. Мутація: повернути виняток <c>!~…TestDatabaseSizeTests</c> у фільтр → червоний
    /// тест вище; перенести клас у інший простір імен → червоний цей.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Сторож_розміру_тестової_бази_в_просторі_імен_Persistence()
    {
        var text = File.ReadAllText(Path.Combine(
            SourceTree.Root, "tests", "Ecr.Infrastructure.Tests", "Persistence", "TestDatabaseSizeTests.cs"));

        Assert.Equal(PersistenceNamespace, NamespaceDecl().Match(text).Groups[1].Value);
        Assert.Contains("class TestDatabaseSizeTests", text, StringComparison.Ordinal);
    }

    private static string StepFilter(string script, string stepName)
    {
        var start = script.IndexOf($"Step '{stepName}'", StringComparison.Ordinal);
        Assert.True(start >= 0, $"У verify-all.ps1 немає кроку '{stepName}'.");

        var next = script.IndexOf("\nStep ", start + 1, StringComparison.Ordinal);
        var body = next < 0 ? script[start..] : script[start..next];

        var filters = Regex.Matches(body, @"--filter\s+'([^']*)'");
        Assert.True(filters.Count == 1, $"У кроці '{stepName}' має бути рівно один літеральний --filter '…', знайдено {filters.Count}.");

        return filters[0].Groups[1].Value;
    }
}
