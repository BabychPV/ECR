using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ integ-calc-pi-1 (людина 10.12, ПОСТІЙНО: «усе налаштовується»): код потоків розрахунку з PI не знає жодного
/// конкретного потоку, вʼюхи, форми чи обʼєкта — імена приходять лише з конфігурації (<c>calc.CalcSubject*</c>).
/// </summary>
/// <remarks>
/// <para>
/// Код потоку (<see cref="StreamCode"/>) перевіряється ВЕСЬ, і коментарі теж: назва конкретного потоку в коментарі — перший
/// крок до гілки <c>if</c> під нього. Суміжний код суб'єктів (<see cref="AdjacentCode"/>: прогін, контролери, конфігурація
/// EF) — лише сам код без коментарів: там є історичні мітки задач (<c>integ-flert-ui</c>), а не гілки під потік.
/// </para>
/// <para>
/// review LOW-1: збіг — без регістру і як ЧАСТИНА ідентифікатора (<c>TOx_HSE372</c>, <c>ToxFlag</c>, <c>isToxRow</c>), але з
/// межі слова чи «горба» camelCase — <c>HasConstraintName</c> не містить «Train». Сід із конфігурацією (дані) сюди не входить.
/// </para>
/// </remarks>
public sealed partial class CalcSubjectStreamNoLiteralsTests
{
    /// <summary>Файли й каталоги коду потоків — увесь текст.</summary>
    private static readonly string[] StreamCode =
    [
        "src/Ecr.Application/Calculations/Subjects/CalcSubjectSync",
        "src/Ecr.Application/Ports/IExternalEventIdSource.cs",
        "src/Ecr.Application/Ports/ICalcSubjectRowSource.cs",
        "src/Ecr.Application/Ports/ICalcSubjectStreamAdminStore.cs",
        "src/Ecr.Adapters.PiAf/PiSqlClientTable.cs",
        "src/Ecr.Domain/Entities/Calculations/CalcSubjectStreamParts.cs",
        "src/Ecr.Infrastructure/Persistence/CalcSubjectSyncStore.cs",
        "src/Ecr.Infrastructure/Persistence/CalcSubjectStreamAdminStore.cs",
        "src/Ecr.Infrastructure/Jobs/CalcSubjectSyncJob.cs",
        "src/Ecr.Api/Controllers/SourceViewsController.cs",
    ];

    /// <summary>Суміжний код суб'єктів розрахунку — лише код (без коментарів).</summary>
    private static readonly string[] AdjacentCode =
    [
        "src/Ecr.Application/Calculations/Subjects/RunCalcSubjectHandler.cs",
        "src/Ecr.Api/Controllers/CalcSubjectsController.cs",
        "src/Ecr.Infrastructure/Persistence/Configurations/CalcSubjectConfiguration.cs",
        "src/Ecr.Application/Calculations/Subjects/CalcSubjectViewRefresh.cs", // ✎ calc-pi-2b
        "src/Ecr.Application/Ports/ICalcSubjectViewGenerator.cs",
        "src/Ecr.Infrastructure/Reporting/CalcSubjectViewGenerator.cs",
    ];

    /// <summary>Заборонені імена (без регістру).</summary>
    private static readonly string[] Names = ["FLERT", "TOX", "Form_30", "Train", "FlareEventFull", "A0010"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    public void Код_потоків_не_містить_імен_конкретних_потоків()
    {
        // ⛔ Самоперевірка першою: пошук, що перестав бачити імена, дав би зелене ні про що.
        // review LOW-1: частина ідентифікатора теж (TOx_HSE372, ToxFlag, isToxRow) — без регістру.
        Assert.Equal(10, Forbidden("FLERT TOX tox Form_301 Train FlareEventFull A0010 TOx_HSE372 ToxFlag isToxRow").Count);
        Assert.Empty(Forbidden("HasConstraintName constraint Formula_30 A00100 detox"));
        Assert.Empty(Forbidden(CodeOnly("var x = 1; // FLERT TOX\n/// <summary>Train</summary>\nvar url = \"https://a\"; // Tox")));
        Assert.Single(Forbidden(CodeOnly("var q = \"FROM TOx_HSE372\"; // коментар")));

        var problems = new List<string>();
        Scan(StreamCode, codeOnly: false, problems);
        Scan(AdjacentCode, codeOnly: true, problems);

        Assert.True(problems.Count == 0,
            "Імʼя конкретного потоку в коді потоків — винеси в конфігурацію (calc.CalcSubject*):" + Environment.NewLine
            + string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// ✎ fx-calc-subject-recalc-triggers (AC-4): тригери перерахунку суб'єктів (штамп входів, ребра зі скрипта, прохід, дозапис
    /// ребер, постановка з задачі джерела) не знають жодної конкретної методології чи шаблону-джерела — ребра виводяться зі
    /// скрипта (<c>REG*</c>, <c>DOCVALUE</c>). Нові файли — увесь текст, змінені наявні — лише код.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Acceptance", "AC-4")]
    public void Тригери_перерахунку_суб_єктів_не_містять_імен_методологій_і_шаблонів()
    {
        Assert.Equal(3, Forbidden("HSE400 Hse400Reader isHse400", TriggerNames).Count);

        var problems = new List<string>();
        Scan(
            [
                "src/Ecr.Application/Calculations/Subjects/CalcSubjectInputEdges.cs",
                "src/Ecr.Application/Calculations/Subjects/CalcSubjectInputStamp.cs",
                "src/Ecr.Infrastructure/Persistence/MethodologyRegistryUseBackfill.cs",
            ],
            codeOnly: false,
            problems,
            TriggerNames);
        Scan(
            [
                "src/Ecr.Application/Calculations/Subjects/CalcSubjectCompositionSweep.cs",
                "src/Ecr.Application/Calculations/Subjects/CalcSubjectService.cs",
                "src/Ecr.Infrastructure/Persistence/CalcSubjectStore.cs",
                "src/Ecr.Infrastructure/Jobs/RegistryImpactRecalculationJob.cs",
            ],
            codeOnly: true,
            problems,
            TriggerNames);

        Assert.True(problems.Count == 0,
            "Імʼя конкретної методології чи шаблону в тригерах суб'єктів — виводь ребро зі скрипта:" + Environment.NewLine
            + string.Join(Environment.NewLine, problems));
    }

    /// <summary>Заборонені в тригерах імена: ті самі, що в потоках, і шаблони-джерела.</summary>
    private static readonly string[] TriggerNames = [.. Names, "HSE400", "GAS_COMPOSITION", "STREAM_CASE"];

    private static void Scan(string[] paths, bool codeOnly, List<string> problems, string[]? names = null)
    {
        var files = paths
            .SelectMany(p =>
            {
                var full = Path.Combine(SourceTree.Root, p);
                return Directory.Exists(full) ? Directory.GetFiles(full, "*.cs", SearchOption.AllDirectories) : [full];
            })
            .ToList();
        Assert.True(files.Count >= paths.Length, "Файлів поменшало — онови перелік.");

        foreach (var file in files)
        {
            Assert.True(File.Exists(file), $"{file} зник — онови перелік.");
            var lines = (codeOnly ? CodeOnly(File.ReadAllText(file)) : File.ReadAllText(file)).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                problems.AddRange(Forbidden(lines[i], names).Select(m => $"{Path.GetRelativePath(SourceTree.Root, file)}:{i + 1}: {m}"));
            }
        }
    }

    /// <summary>
    /// Входження імен без регістру: початок — межа слова (не літера перед ним) або «горб» camelCase (мала літера, потім
    /// велика); <c>A0010</c> — не частина довшого числа.
    /// </summary>
    private static List<string> Forbidden(string line, string[]? names = null)
    {
        var found = new List<string>();
        foreach (var name in names ?? Names)
        {
            for (var at = line.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = line.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                var start = at == 0 || !char.IsLetter(line[at - 1]) || (char.IsLower(line[at - 1]) && char.IsUpper(line[at]));
                var end = at + name.Length;
                var digitTail = name == "A0010" && end < line.Length && char.IsDigit(line[end]);
                if (start && !digitTail)
                {
                    found.Add(line.Substring(at, name.Length));
                }
            }
        }

        return found;
    }

    /// <summary>Текст без коментарів <c>//</c> і <c>/* */</c> (рядкові літерали лишаються; переноси рядків збережено).</summary>
    private static string CodeOnly(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                var verbatim = i > 0 && text[i - 1] == '@';
                result.Append(c);
                i++;
                while (i < text.Length)
                {
                    result.Append(text[i]);
                    if (!verbatim && text[i] == '\\' && i + 1 < text.Length)
                    {
                        result.Append(text[i + 1]);
                        i += 2;
                        continue;
                    }

                    if (text[i] == '"')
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

                    if (text[i] == '\n' && !verbatim)
                    {
                        i++;
                        break;
                    }

                    i++;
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
