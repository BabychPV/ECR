using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ hse400-direct-ref P3 (AC-8, людина 30.11: склад газу — прямо з документа): генератори, сід і дані постачання більше не
/// читають довідник складу. Новий <c>REGFIND</c> по ньому повернув би рік і місяць у формулу, а з ними — переробку щороку.
/// </summary>
/// <remarks>
/// Дозволені збіги названо поіменно з числом і причиною: зайвий збіг — червоно, зниклий теж (перелік не старіє; P4 його спорожнить).
/// Мутаційний доказ: повернути <c>REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', …))</c> у <c>hse400_bridges.py</c> або в модель — обидва
/// тести червоні.
/// </remarks>
public sealed class Hse400DirectRefGeneratorGuardTests
{
    private const string Registry = "LAND_HSE400_COMPOSITION";

    private static readonly string[] Roots =
        ["tools", "src/Ecr.Infrastructure/Persistence/Sql", "docs/delivery/reference-data", "src/Ecr.Web/e2e"];

    private static readonly string[] Extensions = [".ps1", ".psd1", ".py", ".sql", ".json", ".csv", ".ecrs", ".ts", ".cs", ".mjs"];

    /// <summary>Файл → (скільки рядків із кодом довідника, чому лишаються).</summary>
    private static readonly Dictionary<string, (int Lines, string Reason)> Allowed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Persistence/Sql/seed/99-epilogue.sql"] =
            (2, "рядок зв'язки HSE400_LAND_COMPOSITION потрібен до P4: другий набір ребер B80 і відкат на v24 (AC-7)"),
        ["tools/land/Import-LandHse400Composition.ps1"] =
            (3, "імпорт у сам довідник, закритий ключем -AllowDeprecatedRegistry; потрібен лише для відкату, зникає з довідником у P4"),
        ["tools/land/LandHse400Composition.Lib.ps1"] =
            (3, "опис довідника для того самого імпорту; формул не пише, зникає в P4"),
        ["tools/hse400-direct-ref/Hse400DirectRef.Lib.ps1"] =
            (2, "конвертер: шукає старий текст, щоб його замінити"),
        ["tools/hse400-direct-ref/Convert-Hse400Refs.ps1"] = (1, "опис конвертера"),
        ["tools/tests/Hse400-DirectRef.Tests.ps1"] = (13, "тести конвертера: старий текст на вході"),
    };

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Генератори_сід_і_дані_постачання_не_згадують_довідник_складу_крім_названих_збігів()
    {
        var files = Files().ToList();
        Assert.True(files.Count > 300, $"Перевірено лише {files.Count} файлів: корені пошуку зламано.");

        var found = files
            .Select(f => (Path: f, Lines: File.ReadLines(Path.Combine(SourceTree.Root, f)).Count(l => l.Contains(Registry, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Lines > 0)
            .ToDictionary(x => x.Path, x => x.Lines, StringComparer.Ordinal);

        Assert.Equal(
            Allowed.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}: {a.Value.Lines}"),
            found.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}: {a.Value}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Жоден_генератор_не_збирає_REGFIND_по_складу_HSE400()
    {
        // Ім'я довідника могло прийти змінною (як COMPOSITION_REGISTRY у hse400_bridges.py), тож шукаємо й форму ключа.
        var shape = new Regex(@"REGFIND\(\s*['""](?:%s|\$\w+|\{\w+\})['""]\s*,\s*\[Period\]\.Year\s*,\s*\[Period\]\.Sequence", RegexOptions.IgnoreCase);
        var hits = Files()
            .Where(f => f.StartsWith("tools/land/", StringComparison.Ordinal) || f.StartsWith("tools/hse400/", StringComparison.Ordinal))
            .Where(f => shape.IsMatch(File.ReadAllText(Path.Combine(SourceTree.Root, f))))
            .ToList();

        Assert.Empty(hits);
    }

    private static IEnumerable<string> Files()
        => Roots
            .Select(r => Path.Combine(SourceTree.Root, r.Replace('/', Path.DirectorySeparatorChar)))
            .Select(d => Directory.Exists(d) ? d : throw new DirectoryNotFoundException($"Корінь пошуку не існує: {d}. Сторож не мовчить про зниклий корінь."))
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'))
            .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)
                        && !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal)
                        && !f.Contains("/node_modules/", StringComparison.Ordinal));
}