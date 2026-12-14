using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ no-hardcode-templates (людина 14.12, ПОСТІЙНЕ: «надалі ми не маємо мати хардкоду»; квіз 14.12 п. 5 — «так»): код у
/// <c>src/</c> не знає кодів конкретних шаблонів, довідників, таблиць і рядків замовника — вони живуть у даних (опис
/// шаблону, <c>RowDef.ExportName</c>, <c>RegistryDef.SystemRole</c>, ребра DOCVALUE методологій).
/// </summary>
/// <remarks>
/// <para>
/// Сканується код <c>src/**/*.cs|ts|tsx</c> без коментарів (рядкові літерали лишаються — саме в них коди і живуть).
/// Поза скануванням — дані й тести: міграції, <c>Sql/</c> (сід), <c>schema.d.ts</c> (згенерований), <c>e2e/</c>,
/// <c>__tests__/</c>, <c>src/test/</c>, <c>*.test.ts(x)</c>.
/// </para>
/// <para>
/// Храповик: наявні входження — у <c>NoTemplateCodeLiterals.baseline.txt</c> (<c>файл|код</c>). Нове входження — червоне;
/// входження, що зникло з коду, але лишилося в baseline, — теж червоне: рядок треба видалити, тож список лише
/// скорочується. Наприкінці картки no-hardcode-templates baseline порожній.
/// </para>
/// </remarks>
public sealed partial class NoTemplateCodeLiteralsTests
{
    private const string BaselineFile = "tests/Ecr.Architecture.Tests/NoTemplateCodeLiterals.baseline.txt";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Acceptance", "AC-3")]
    public void Пошук_бачить_коди_в_літералах_і_не_бачить_у_коментарях()
    {
        // ⛔ Самоперевірка першою: пошук, що перестав бачити коди, дав би зелене ні про що.
        Assert.Equal(["LAND_X"], Codes("var code = \"LAND_X\";"));
        Assert.Equal(["HSE400"], Codes("const t = 'HSE400';"));
        Assert.Equal(["FG_Makat", "F_Density_20", "S3_9"], Codes("x = `FG_Makat:F_Density_20:S3_9`;"));
        Assert.Equal(["HSE400"], Codes("const re = /HSE400/;"));
        Assert.Equal(["NAE_TREE", "STREAM_CASE", "FLERT"], Codes("a(\"NAE_TREE\"); b(@\"STREAM_CASE\"); c(\"FLERT\");"));
        Assert.Empty(Codes("// LAND_X\n/// <c>HSE400</c>\n/* FG_Makat */ var url = \"https://x\"; // FLERT"));
        Assert.Empty(Codes("var s = \"a // b\"; class Hse400Reader { Landing landX; streamCase; }"));
        Assert.Empty(Codes("var x = \"FLERTING STREAMS COMPONENTS HSE40 T1\";"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Acceptance", "AC-3")]
    public void Код_у_src_не_містить_нових_кодів_шаблонів_довідників_і_рядків()
    {
        var found = Scan();
        Assert.True(found.Count > 0, "Сканування нічого не знайшло — перевір обхід src/ (baseline ще не порожній).");

        var baselinePath = Path.Combine(SourceTree.Root, BaselineFile);
        var baseline = File.ReadAllLines(baselinePath)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);

        var added = found.Except(baseline, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var gone = baseline.Except(found, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        Assert.True(added.Count == 0,
            "Код конкретного шаблону/довідника/таблиці/рядка в src/ — винеси в дані (RowDef.ExportName, RegistryDef.SystemRole, "
            + "ребра DOCVALUE методології, налаштування проєкту). Нові входження:" + Environment.NewLine
            + string.Join(Environment.NewLine, added));
        Assert.True(gone.Count == 0,
            $"Входження зникли з коду — видали ці рядки з {BaselineFile} (список лише скорочується):" + Environment.NewLine
            + string.Join(Environment.NewLine, gone));
    }

    /// <summary>Усі пари <c>файл|код</c> у коді <c>src/</c>.</summary>
    private static HashSet<string> Scan()
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in SourceTree.Walk(Path.Combine(SourceTree.Root, "src")))
        {
            var relative = Path.GetRelativePath(SourceTree.Root, file).Replace('\\', '/');
            if (!InScope(relative))
            {
                continue;
            }

            foreach (var code in Codes(File.ReadAllText(file)))
            {
                result.Add($"{relative}|{code}");
            }
        }

        return result;
    }

    /// <summary>Чи файл — код, що сканується (не дані, не згенероване, не тест).</summary>
    private static bool InScope(string relative)
    {
        if (!(relative.EndsWith(".cs", StringComparison.Ordinal)
              || relative.EndsWith(".ts", StringComparison.Ordinal)
              || relative.EndsWith(".tsx", StringComparison.Ordinal)))
        {
            return false;
        }

        string[] excludedParts = ["/Migrations/", "/Sql/", "/e2e/", "/__tests__/", "/src/test/"];
        return !excludedParts.Any(p => relative.Contains(p, StringComparison.Ordinal))
               && !relative.EndsWith("schema.d.ts", StringComparison.Ordinal)
               && !relative.EndsWith(".test.ts", StringComparison.Ordinal)
               && !relative.EndsWith(".test.tsx", StringComparison.Ordinal);
    }

    /// <summary>Коди в тексті без коментарів, у порядку першої появи, без повторів.</summary>
    private static List<string> Codes(string text)
        => Token().Matches(CodeOnly(text)).Select(m => m.Value).Where(t => CodePattern().IsMatch(t)).Distinct().ToList();

    [GeneratedRegex("[A-Za-z0-9_]+")]
    private static partial Regex Token();

    /// <summary>
    /// Коди замовника: префікси шаблонів/довідників/таблиць (<c>LAND_</c>, <c>HSE400</c>, <c>FG_</c>, <c>AIR_</c>, <c>NAE_</c>,
    /// <c>FLARE_</c>, <c>GAS_</c>, <c>STREAM…</c>), коди системних довідників складу (<c>STREAM</c>, <c>COMPONENT</c>),
    /// рядок-формула <c>F_…</c> і адреси рядків старих книг (<c>S3_9</c>, <c>T7_00</c>). Регістр значущий: ідентифікатори
    /// коду (<c>Hse400Reader</c>, <c>streamCase</c>) — не коди.
    /// </summary>
    [GeneratedRegex(@"^(?:(?:LAND|FLERT|FG|LPG|LP|ERA|AIR|NAE|TOX|FLARE|GAS|STREAM|HSE\d{3})_[A-Za-z0-9_]+|HSE\d{3}|FLERT|STREAM|COMPONENT|F_[A-Za-z0-9_]*|[ST]\d+[a-z]?_\d+)$")]
    private static partial Regex CodePattern();

    /// <summary>
    /// Текст без коментарів <c>//</c> і <c>/* */</c>; рядкові літерали <c>"…"</c>, <c>@"…"</c>, <c>'…'</c>, <c>`…`</c>
    /// лишаються (у них <c>//</c> — не коментар); переноси рядків збережено.
    /// </summary>
    private static string CodeOnly(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is '"' or '\'' or '`')
            {
                var verbatim = c == '"' && i > 0 && text[i - 1] == '@';
                result.Append(c);
                i++;
                while (i < text.Length)
                {
                    var ch = text[i];
                    result.Append(ch);
                    if (!verbatim && ch == '\\' && i + 1 < text.Length)
                    {
                        result.Append(text[i + 1]);
                        i += 2;
                        continue;
                    }

                    if (ch == c)
                    {
                        if (verbatim && i + 1 < text.Length && text[i + 1] == '"')
                        {
                            result.Append('"');
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                    if (ch == '\n' && c != '`' && !verbatim)
                    {
                        break;
                    }
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    if (text[i] == '\n')
                    {
                        result.Append('\n');
                    }

                    i++;
                }

                i += 2;
                continue;
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }
}
