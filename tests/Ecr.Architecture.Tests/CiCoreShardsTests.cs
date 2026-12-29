using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ 2026-11-30 (ci-core-timeout): <c>Ecr.Infrastructure.Tests</c> іде вісьмома кроками конвеєра
/// («Тести .NET», Persistence 1, Persistence 2, Persistence 3, Jobs 1, Jobs 2, Reporting 1, Reporting 2). Сторож рахує за сирцями, що КОЖЕН тестовий клас
/// проєкту потрапляє рівно в один крок: не випадає й не дублюється, і що кожен новий крок не порожній.
/// </summary>
/// <remarks>
/// ⛔ Фільтр <c>dotnet test --filter</c>, що не відібрав жодного тесту, — успіх із нулем тестів. Тому окремо
/// стерегтимемо непорожність кроків (а не лише взаємну виключність), інакше перейменування простору імен
/// дало б зелений шард без тестів. Обчислення фільтра — власний мінімальний інтерпретатор
/// (<c>&amp;</c>, <c>|</c>, дужки, <c>~</c>, <c>!~</c> по <c>FullyQualifiedName</c>).
/// </remarks>
public sealed partial class CiCoreShardsTests
{
    internal static readonly string[] Steps =
    [
        "Тести .NET",
        "Тести Infrastructure (Persistence 1)",
        "Тести Infrastructure (Persistence 2)",
        "Тести Infrastructure (Persistence 3)",
        "Тести Infrastructure (Jobs 1)",
        "Тести Infrastructure (Jobs 2)",
        "Тести Infrastructure (Reporting 1)",
        "Тести Infrastructure (Reporting 2)",
    ];

    [GeneratedRegex(@"(?m)^\s*namespace\s+([A-Za-z0-9_.]+)")]
    private static partial Regex NamespaceDecl();

    [GeneratedRegex(@"\[(?:Fact|Theory)\b")]
    private static partial Regex TestAttribute();

    // The declaration only: a comment may have the word too ("the class has ...").
    [GeneratedRegex(@"(?m)^\s*(?:(?:public|internal|sealed|static|abstract|partial)\s+)+class\s+([A-Za-z0-9_]+)")]
    private static partial Regex ClassDecl();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Кожен_тестовий_клас_Infrastructure_у_рівно_одному_кроці_і_жоден_крок_не_порожній()
    {
        var script = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "verify-all.ps1"));
        var filters = Steps.ToDictionary(s => s, s => StepFilter(script, s));

        var classes = TestClasses();
        Assert.True(classes.Count > 300, $"Знайдено лише {classes.Count} тестових класів Infrastructure — сторож зламаний.");

        var wrong = new List<string>();
        var perStep = Steps.ToDictionary(s => s, _ => 0);
        foreach (var fqn in classes)
        {
            var hit = Steps.Where(s => Matches(filters[s], fqn)).ToList();
            if (hit.Count != 1)
            {
                wrong.Add($"{fqn}: {(hit.Count == 0 ? "жодного кроку" : string.Join(" + ", hit))}");
            }
            else
            {
                perStep[hit[0]]++;
            }
        }

        Assert.True(wrong.Count == 0, "Тестовий клас має йти рівно одним кроком:\n" + string.Join("\n", wrong.Take(20)));

        // Непорожність нових кроків (нуль тестів = зелений код виходу).
        foreach (var step in Steps.Where(s => s.Contains("Jobs") || s.Contains("Reporting") || s.Contains("Persistence")))
        {
            Assert.True(perStep[step] >= 20, $"Крок '{step}' відбирає лише {perStep[step]} тестових класів — простір імен/префікс переїхав?");
        }
    }

    /// <summary>Усі тестові класи <c>Ecr.Infrastructure.Tests</c> (повне ім'я = простір імен + клас).</summary>
    internal static List<string> TestClasses()
    {
        var root = Path.Combine(SourceTree.Root, "tests", "Ecr.Infrastructure.Tests");
        var sep = Path.DirectorySeparatorChar;
        var result = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{sep}obj{sep}", StringComparison.Ordinal) || file.Contains($"{sep}bin{sep}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (!TestAttribute().IsMatch(text))
            {
                continue;
            }

            var ns = NamespaceDecl().Match(text).Groups[1].Value;
            var cls = ClassDecl().Match(text).Groups[1].Value;
            result.Add($"{ns}.{cls}");
        }

        return result;
    }

    internal static string StepBody(string script, string stepName)
    {
        var start = script.IndexOf($"Step '{stepName}'", StringComparison.Ordinal);
        Assert.True(start >= 0, $"У verify-all.ps1 немає кроку '{stepName}'.");

        var next = script.IndexOf("\nStep ", start + 1, StringComparison.Ordinal);
        return next < 0 ? script[start..] : script[start..next];
    }

    internal static string StepFilter(string script, string stepName)
    {
        var body = StepBody(script, stepName);
        var filters = Regex.Matches(body, @"--filter\s+'([^']*)'");
        Assert.True(filters.Count == 1, $"У кроці '{stepName}' має бути рівно один літеральний --filter '…', знайдено {filters.Count}.");
        return filters[0].Groups[1].Value;
    }

    // --- мінімальний інтерпретатор фільтра: or := and ('|' and)* ; and := atom ('&' atom)* ; atom := '(' or ')' | FQN(!~|~)text ---
    internal static bool Matches(string filter, string fqn)
    {
        var pos = 0;
        var value = Or(filter, ref pos, fqn);
        Assert.Equal(filter.Length, pos);
        return value;
    }

    private static bool Or(string f, ref int pos, string fqn)
    {
        var value = And(f, ref pos, fqn);
        while (pos < f.Length && f[pos] == '|')
        {
            pos++;
            var rhs = And(f, ref pos, fqn);
            value |= rhs;
        }

        return value;
    }

    private static bool And(string f, ref int pos, string fqn)
    {
        var value = Atom(f, ref pos, fqn);
        while (pos < f.Length && f[pos] == '&')
        {
            pos++;
            var rhs = Atom(f, ref pos, fqn);
            value &= rhs;
        }

        return value;
    }

    private static bool Atom(string f, ref int pos, string fqn)
    {
        if (f[pos] == '(')
        {
            pos++;
            var inner = Or(f, ref pos, fqn);
            Assert.Equal(')', f[pos]);
            pos++;
            return inner;
        }

        const string Prefix = "FullyQualifiedName";
        Assert.StartsWith(Prefix, f[pos..], StringComparison.Ordinal);
        pos += Prefix.Length;
        var negate = f[pos] == '!';
        if (negate)
        {
            pos++;
        }

        Assert.Equal('~', f[pos]);
        pos++;
        var end = pos;
        while (end < f.Length && f[end] != '&' && f[end] != '|' && f[end] != ')')
        {
            end++;
        }

        var text = f[pos..end];
        pos = end;
        return fqn.Contains(text, StringComparison.Ordinal) != negate;
    }
}
