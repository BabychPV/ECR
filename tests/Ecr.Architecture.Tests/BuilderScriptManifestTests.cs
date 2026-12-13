// tests/Ecr.Architecture.Tests/BuilderScriptManifestTests.cs
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// integ-ms-builders-script (P-1124-1, людина 13.12 варіант A): збирачі стендів Land і HSE400 заводять методології одразу на
/// ECR Script з текстів, паритет яких із формульним шляхом доведено інструментом <c>parity</c>. Сторож тримає дві речі:
/// кожен текст дорівнює SHA-256 свого маніфесту <c>parity-verified.json</c> (текст без нового доказу паритету — червоне),
/// і шлях збирачів, який будує методології, не кличе формульних дій (formulas/outputs/rules/category-rule/constants, імпорт
/// пакета AF) — інакше виведення формульного API (integ-ms-formulas-api-retire) зламало б збирання стенда.
/// </summary>
/// <remarks>
/// Мутації: змінити число в <c>ECW_C05_01.ecrs</c> — перший тест червоний; повернути в <c>Stage-Methodologies</c> виклик
/// <c>…/versions/$vid/formulas</c> — другий червоний.
/// </remarks>
public sealed partial class BuilderScriptManifestTests
{
    private static readonly string[] ManifestDirs =
    [
        "docs/delivery/reference-data/land-template/script",
        "tools/hse400/script",
    ];

    [GeneratedRegex(@"/(formulas|outputs|rules|category-rule|constants|categories)\b|methodologies/import", RegexOptions.CultureInvariant)]
    private static partial Regex FormulaAction();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1124-1")]
    public void Кожен_текст_збирача_дорівнює_SHA_свого_маніфесту_паритету()
    {
        var problems = new List<string>();
        var total = 0;
        foreach (var relative in ManifestDirs)
        {
            var dir = Path.Combine(SolutionRoot(), relative.Replace('/', Path.DirectorySeparatorChar));
            var manifest = Path.Combine(dir, "parity-verified.json");
            Assert.True(File.Exists(manifest), $"Немає маніфесту паритету {manifest}.");
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            foreach (var item in document.RootElement.GetProperty("methodologies").EnumerateArray())
            {
                total++;
                var file = Path.Combine(dir, item.GetProperty("file").GetString()!);
                if (!File.Exists(file))
                {
                    problems.Add($"{relative}: немає {file}");
                    continue;
                }

                var actual = Sha(File.ReadAllText(file, Encoding.UTF8));
                var expected = item.GetProperty("sha256").GetString()!.ToLowerInvariant();
                if (actual != expected)
                {
                    problems.Add($"{relative}/{item.GetProperty("file").GetString()}: SHA {actual}, у маніфесті {expected}");
                }
            }

            var listed = document.RootElement.GetProperty("methodologies").EnumerateArray()
                .Select(i => i.GetProperty("file").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            problems.AddRange(Directory.GetFiles(dir, "*.ecrs")
                .Select(Path.GetFileName)
                .Where(f => !listed.Contains(f!))
                .Select(f => $"{relative}/{f}: текст поза маніфестом паритету"));
        }

        Assert.True(total >= 11, $"У маніфестах підозріло мало текстів: {total}.");
        Assert.True(
            problems.Count == 0,
            "Тексти методологій збирачів не збігаються з маніфестом паритету (новий текст - новий доказ `parity`, "
            + "tools/land/README.md, «Методології на ECR Script»):\n" + string.Join("\n", problems));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1124-1")]
    public void Шлях_збирачів_що_будує_методології_не_кличе_формульних_дій()
    {
        var land = File.ReadAllText(Path.Combine(SolutionRoot(), "tools", "land", "Build-LandTemplate.ps1"));
        var hse400 = File.ReadAllText(Path.Combine(SolutionRoot(), "tools", "hse400", "Build-Hse400Template.ps1"));

        var offenders = new List<string>();
        foreach (var function in new[] { "Stage-Methodologies", "Bind-ResultColumns" })
        {
            offenders.AddRange(CodeLines(FunctionBody(land, function))
                .Where(l => FormulaAction().IsMatch(l))
                .Select(l => $"Build-LandTemplate.ps1 {function}: {l.Trim()}"));
        }

        offenders.AddRange(CodeLines(hse400)
            .Where(l => FormulaAction().IsMatch(l))
            .Select(l => $"Build-Hse400Template.ps1: {l.Trim()}"));

        Assert.True(offenders.Count == 0, "Формульні дії у шляху збирання методологій:\n" + string.Join("\n", offenders));
        Assert.Contains("/methodologies/package/import", FunctionBody(land, "Stage-Methodologies"), StringComparison.Ordinal);
        Assert.Contains("{0}/script", hse400, StringComparison.Ordinal);
    }

    private static string FunctionBody(string text, string name)
    {
        var match = Regex.Match(text, @"(?m)^function " + Regex.Escape(name) + @"\b");
        var start = match.Success ? match.Index : -1;
        Assert.True(start >= 0, $"Немає функції {name}.");
        var next = text.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        var next2 = text.IndexOf("\n# ====", start + 1, StringComparison.Ordinal);
        var end = new[] { next, next2, text.Length }.Where(i => i > 0).Min();
        return text[start..end];
    }

    private static IEnumerable<string> CodeLines(string text)
        => text.Split('\n').Where(l => !l.TrimStart().StartsWith('#'));

    private static string Sha(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return Convert.ToHexStringLower(SHA256.HashData(new UTF8Encoding(false).GetBytes(normalized)));
    }

    private static string SolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln not found.");
    }
}
