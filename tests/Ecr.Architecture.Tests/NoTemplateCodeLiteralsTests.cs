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
/// Храповик: наявні входження — у <c>NoTemplateCodeLiterals.baseline.txt</c> (<c>файл|код|кількість</c>). Нова пара чи ще
/// одне входження — червоне; входжень стало менше — теж червоне, доки рядок не зменшено; сума baseline не вища за стелю
/// (лише спадає). Наприкінці картки no-hardcode-templates baseline порожній.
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

    /// <summary>
    /// ✎ L-огляд #1206 (MED): сума входжень baseline — РІВНО ця стала, і стала лише ЗМЕНШУЄТЬСЯ (людина 14.12: «лише
    /// скорочується»). Кожне зменшення baseline вимагає зменшити сталу в тому ж коміті — тож «прибрав одне, додав інше пізніше»
    /// червоне: новий рядок піднімає суму над зафіксованою сталою. Підняти сталу — видима в рев'ю зміна рішення.
    /// </summary>
    /// <remarks>✎ PR11 (16.12): baseline порожній — стала 0, будь-яке входження в src/ червоне.</remarks>
    private const int MaxBaselineTotal = 0;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Acceptance", "AC-3")]
    public void Код_у_src_не_містить_нових_кодів_шаблонів_довідників_і_рядків()
    {
        var found = Scan(out var scannedFiles);

        // ✎ PR11: baseline порожній, тож «нічого не знайдено» — норма; доказ, що обхід src/ живий, — кількість файлів.
        Assert.True(scannedFiles > 500, $"Сканування переглянуло лише {scannedFiles} файлів — перевір обхід src/.");

        var baselinePath = Path.Combine(SourceTree.Root, BaselineFile);
        var lines = File.ReadAllLines(baselinePath);
        if (Environment.GetEnvironmentVariable("ECR_UPDATE_NO_HARDCODE_BASELINE") == "1")
        {
            // ⚠ Як знімок OpenAPI: перезапис — явна дія, тест однаково падає; стеля MaxBaselineTotal не дає baseline рости.
            File.WriteAllLines(baselinePath, [.. lines.TakeWhile(l => l.StartsWith('#')),
                .. found.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}|{x.Value}")]);
            Assert.Fail($"Baseline перезаписано: {baselinePath}. Перевір діф (лише менше) і закоміть.");
        }

        var violations = Compare(found, ParseBaseline(lines), MaxBaselineTotal);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// ✎ L-огляд #1206: храповик рахує входження на (файл, код). Мутаційні докази — на чистій функції <see cref="Compare"/>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Acceptance", "AC-3")]
    public void Храповик_червоніє_на_новому_рядку_baseline_і_на_ще_одному_входженні()
    {
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal) { ["src/A.cs|HSE400"] = 2, ["src/B.cs|F_"] = 1 };

        // Без змін — чисто.
        Assert.Empty(Compare(new Dictionary<string, int>(baseline, StringComparer.Ordinal), baseline, 3));

        // Ще одне входження в уже внесеному файлі — червоне.
        var more = new Dictionary<string, int>(baseline, StringComparer.Ordinal) { ["src/A.cs|HSE400"] = 3 };
        Assert.Contains(Compare(more, baseline, 3), v => v.Contains("src/A.cs|HSE400", StringComparison.Ordinal));

        // Новий код у новому файлі — червоне.
        var added = new Dictionary<string, int>(baseline, StringComparer.Ordinal) { ["src/C.cs|LAND_X"] = 1 };
        Assert.Contains(Compare(added, baseline, 3), v => v.Contains("src/C.cs|LAND_X", StringComparison.Ordinal));

        // Новий рядок baseline разом із кодом (спроба «узаконити») — сума над стелею, червоне.
        var widened = new Dictionary<string, int>(added, StringComparer.Ordinal);
        Assert.Contains(Compare(widened, widened, 3), v => v.Contains("стел", StringComparison.Ordinal));

        // Входжень стало менше — baseline треба зменшити (червоне, доки рядок не оновлено).
        var fewer = new Dictionary<string, int>(StringComparer.Ordinal) { ["src/A.cs|HSE400"] = 1, ["src/B.cs|F_"] = 1 };
        Assert.Contains(Compare(fewer, baseline, 3), v => v.Contains("зменш", StringComparison.Ordinal));

        // ✎ L-огляд #1207 (MED): baseline зменшено, а стелю — ні — червоне (стеля мусить точно дорівнювати сумі).
        Assert.Contains(Compare(fewer, fewer, 3), v => v.Contains("MaxBaselineTotal", StringComparison.Ordinal));
        Assert.Empty(Compare(fewer, fewer, 2));

        // «Прибрав одне, додав інше деінде»: після зменшення стела 2; новий код у новому файлі з рядком baseline — червоне.
        var swapped = new Dictionary<string, int>(fewer, StringComparer.Ordinal) { ["src/C.cs|LAND_X"] = 1 };
        Assert.NotEmpty(Compare(swapped, swapped, 2));
    }

    /// <summary>Порушення храповика: нові пари, більше входжень, сума baseline над стелею, незафіксоване зменшення.</summary>
    private static List<string> Compare(
        IReadOnlyDictionary<string, int> found, IReadOnlyDictionary<string, int> baseline, int maxTotal)
    {
        var result = new List<string>();
        var total = baseline.Values.Sum();
        if (total > maxTotal)
        {
            result.Add($"Сума входжень baseline {total} вища за стелю {maxTotal}: baseline лише скорочується, нові рядки чи "
                + "більші числа заборонені (no-hardcode-templates, людина 14.12).");
        }
        else if (total < maxTotal)
        {
            result.Add($"Сума входжень baseline {total} нижча за стелю {maxTotal}: зменш MaxBaselineTotal до {total} у тому ж "
                + "коміті — інакше звільнене місце дозволило б додати новий код (храповик фіксує кожне зменшення).");
        }

        foreach (var (key, count) in found.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var allowed = baseline.GetValueOrDefault(key);
            if (count > allowed)
            {
                result.Add($"Код конкретного шаблону/довідника/таблиці/рядка в src/ — винеси в дані (RowDef.ExportName, "
                    + $"RegistryDef.SystemRole, ребра DOCVALUE методології, налаштування проєкту): {key} — {count} входжень, "
                    + $"дозволено {allowed}.");
            }
        }

        foreach (var (key, count) in baseline.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var now = found.GetValueOrDefault(key);
            if (now < count)
            {
                result.Add($"Входжень стало менше — зменш рядок у {BaselineFile}: {key}|{now} (було {count}; 0 — видали рядок).");
            }
        }

        return result;
    }

    /// <summary>Рядки <c>файл|код|кількість</c> baseline.</summary>
    private static Dictionary<string, int> ParseBaseline(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')))
        {
            var cut = line.LastIndexOf('|');
            result.Add(line[..cut], int.Parse(line[(cut + 1)..], System.Globalization.CultureInfo.InvariantCulture));
        }

        return result;
    }

    /// <summary>Кількість входжень <c>файл|код</c> у коді <c>src/</c>.</summary>
    private static Dictionary<string, int> Scan(out int scannedFiles)
    {
        scannedFiles = 0;
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in SourceTree.Walk(Path.Combine(SourceTree.Root, "src")))
        {
            var relative = Path.GetRelativePath(SourceTree.Root, file).Replace('\\', '/');
            if (!InScope(relative))
            {
                continue;
            }

            scannedFiles++;
            foreach (var code in AllCodes(File.ReadAllText(file)))
            {
                var key = $"{relative}|{code}";
                result[key] = result.GetValueOrDefault(key) + 1;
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
    private static List<string> Codes(string text) => AllCodes(text).Distinct().ToList();

    /// <summary>Усі входження кодів у тексті без коментарів (з повторами).</summary>
    private static IEnumerable<string> AllCodes(string text)
        => Token().Matches(CodeOnly(text)).Select(m => m.Value).Where(t => CodePattern().IsMatch(t));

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
