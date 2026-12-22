using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ R3 row-active-condition F1 (DESIGN §10.2 п.3, AC-2): «рядок не рахується» вирішує ЛИШЕ провайдер
/// <c>IRowExclusion</c> (<c>RowExclusionProvider</c> + <c>ScriptRowActivity</c>). Ніхто інший не читає
/// <c>Methodology.RowActivityFilter</c>, не кличе <c>IRowActivityFilterSource</c> / <c>RowActivityFilterSpec.Admits</c> /
/// <c>RowActivityFilterResolution.Admits</c> і не обчислює умови скрипта (<c>MatchEvaluator.Evaluate</c> — це <c>where</c> /
/// <c>active when</c>). Інакше знову з'являються два джерела, що розходяться (дефект, який бачила людина 29.11: «Required» на
/// рядку, який розрахунок виключив).
/// </summary>
/// <remarks>
/// <para>
/// Виняткові файли — ЯВНИЙ список із причиною: сам провайдер і його джерела даних, опис поля (домен, EF, міграції), шлях запису
/// прапорця (закривається у F6) і читання для міграції скриптів (read-only, не оцінка рядка). Коментарі пропускаються.
/// </para>
/// <para>
/// Мутація: повернути в <c>MethodologyRequiredInputs.ResolveAsync</c> виклик <c>rowActivity.ResolveForMethodologiesAsync</c>
/// (параметр <c>IRowActivityFilterSource</c>) або в <c>ScriptRowSelector</c> цикл з <c>MatchEvaluator.Evaluate</c> — сторож
/// червоніє з файлом і рядком.
/// </para>
/// </remarks>
public sealed class RowExclusionSingleSourceGuardTests(ITestOutputHelper output)
{
    /// <summary>Виняткові файли/каталоги (префікс шляху відносно кореня, з <c>/</c>) → причина.</summary>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Calculations/RowExclusion/"] = "провайдер IRowExclusion — єдине місце рішення",
        ["src/Ecr.Application/Ports/IRowActivityFilterSource.cs"] = "порт legacy-даних провайдера (D-425)",
        ["src/Ecr.Infrastructure/Persistence/RowActivityFilterSource.cs"] = "реалізація джерела legacy-даних провайдера",
        ["src/Ecr.Infrastructure/Persistence/RowExclusionFactory.cs"] = "збирає той самий провайдер для задач без контейнера",
        ["src/Ecr.Infrastructure/DependencyInjection.cs"] = "реєстрація джерела даних провайдера",
        ["src/Ecr.Domain/Entities/Calculations/Methodology.cs"] = "опис поля контейнера",
        ["src/Ecr.Domain/Entities/Calculations/RowActivityFilterSpec.cs"] = "формат поля контейнера",
        ["src/Ecr.Infrastructure/Persistence/Configurations/CalculationsConfiguration.cs"] = "EF-відображення поля",
        ["src/Ecr.Infrastructure/Persistence/Migrations/"] = "EF-міграції",
        ["src/Ecr.Application/Calculations/MethodologyAuthoringHandlers.cs"] = "шлях ЗАПИСУ прапорця (PUT row-activity-filter) — прибирається у F6",
        ["src/Ecr.Infrastructure/Persistence/VersionSourceReader.cs"] = "міграція скриптів: читає збережений прапорець, щоб ЗГЕНЕРУВАТИ `active when` (read-only)",
        ["src/Ecr.Infrastructure/Persistence/RegistryDeletionStore.cs"] = "видалення довідника: SQL-скан посилань на значення прапорця (read-only, рішення про рядок не приймає)",
        ["src/Ecr.Infrastructure/Persistence/MethodologyImplicitRegistryUses.cs"] =
            "records WHICH registry the stored flag names in cfg.RegistryUse (set-based SQL, read-only, decides no row)",
        ["src/Ecr.Application/Calculations/Scripting/Migration/"] = "міграція скриптів: відбиток/джерело версії (read-only)",
        ["src/Ecr.Application/Calculations/Package/"] = "пакет методологій: читає збережений прапорець лише щоб ПОПЕРЕДИТИ, що імпорт його не переносить (read-only, рішення про рядок не приймає)",
        ["src/Ecr.Scripting/"] = "визначення MatchEvaluator",
    };

    private static readonly string[] ScannedDirectories = ["tools", "Sql"];

    private static readonly Regex[] Patterns =
    [
        // Читання поля контейнера (не RowActivityFilterSpec/Source/Resolution/Dto).
        new(@"\.RowActivityFilter\b(?![A-Za-z])", RegexOptions.Compiled),

        // Пряме джерело legacy-даних.
        new(@"\bIRowActivityFilterSource\b|\bnew\s+RowActivityFilterSource\s*\(", RegexOptions.Compiled),

        // Оцінка рядка повз провайдер.
        new(@"\bRowActivityFilterSpec\.Admits\s*\(|\bRowActivityFilterResolution\b|\.Admits\s*\(", RegexOptions.Compiled),

        // Обчислення умов скрипта (where / active when) повз ScriptRowActivity.
        new(@"\bMatchEvaluator\.Evaluate\s*\(", RegexOptions.Compiled),

        // ✎ R3 F2 (AC-15): код запису статусу літералом — рішення «рядок не рахується» зашите повз правило таблиці/провайдер
        // (регістр значущий: «Running»/«Queued» — стани задач, не коди записів довідника статусу).
        new(@"""(INACTIVE|RUNNING|NOTRUNNING)""|""LAND_GENERIC_EQUIPSTATUS""", RegexOptions.Compiled),
    ];

    /// <summary>
    /// ✎ R3 F2 (AC-15): пряма класифікація речень скрипта — лише провайдер і рушій прогону (<c>ScriptRowSelector</c>: розрахунок
    /// бере ту саму функцію, бо має власне читання рядків); будь-хто інший — обхід провайдера.
    /// </summary>
    private static readonly Regex DirectClassify = new(@"\bScriptRowActivity\.Classify\s*\(", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> DirectClassifyAllowed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Calculations/RowExclusion/"] = "провайдер",
        ["src/Ecr.Calculations/ScriptRowSelector.cs"] = "рушій прогону: та сама функція над рядками зрізу розрахунку",
    };

    /// <summary>Файли, яким дозволено називати довідник статусу Land кодом (не рішення про рядок).</summary>
    private static readonly Dictionary<string, string> StatusLiteralAllowed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Registries/Deletion/RegistryDeletionHandler.cs"] = "системні довідники, які не можна видалити (не рішення про рядок)",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Пряма_класифікація_скрипта_лише_у_провайдері_й_прогоні()
    {
        var root = SolutionRoot();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal)
                || DirectClassifyAllowed.Keys.Any(prefix => relative.StartsWith(prefix, StringComparison.Ordinal)))
            {
                continue;
            }

            var line = 0;
            foreach (var text in File.ReadLines(file))
            {
                line++;
                if (!IsComment(text) && DirectClassify.IsMatch(text))
                {
                    offenders.Add($"{relative}:{line}: {text.Trim()}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "ScriptRowActivity.Classify повз провайдер IRowExclusion:\n" + string.Join("\n", offenders.Order(StringComparer.Ordinal)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Рядок_не_рахується_вирішує_лише_провайдер_IRowExclusion()
    {
        var root = SolutionRoot();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal)
                || Allowed.Keys.Any(prefix => relative.StartsWith(prefix, StringComparison.Ordinal)))
            {
                continue;
            }

            var literalAllowed = StatusLiteralAllowed.ContainsKey(relative);
            var line = 0;
            foreach (var text in File.ReadLines(file))
            {
                line++;
                if (!IsComment(text) && Patterns.Any(p => p.IsMatch(text) && !(literalAllowed && p == Patterns[^1])))
                {
                    offenders.Add($"{relative}:{line}: {text.Trim()}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Рішення «рядок не рахується» повз IRowExclusion (RowActivityFilter / active when мають одне джерело — провайдер):\n"
            + string.Join("\n", offenders.Order(StringComparer.Ordinal)));
    }

    /// <summary>Самоперевірка шаблонів: названі форми ловляться, дозволені — ні.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("var raw = methodology.RowActivityFilter;", true)]
    [InlineData("IRowActivityFilterSource? rowActivity = null)", true)]
    [InlineData("var filters = await new RowActivityFilterSource(db)", true)]
    [InlineData("if (!RowActivityFilterSpec.Admits(statuses, id))", true)]
    [InlineData("&& !activity!.Admits(instance.TableDefId, column => x)", true)]
    [InlineData("if (clause.Active is { } a && !MatchEvaluator.Evaluate(a, text, entry))", true)]
    [InlineData("IRowExclusion? rowExclusion = null)", false)]
    [InlineData("var spec = RowActivityFilterSpec.TryParse(filter)", false)]
    [InlineData("&& RowExclusionRule.IsExcluded(rule.Classify(valueOf)))", false)]
    [InlineData("public sealed record MethodologyRowActivityFilterDto(int MethodologyId, string? RowActivityFilter);", false)]
    [InlineData("if (status == \"INACTIVE\") continue;", true)]
    [InlineData("var registry = \"LAND_GENERIC_EQUIPSTATUS\";", true)]
    [InlineData("if (job.State == \"Running\") continue;", false)]
    public void Шаблони_сторожа_ловлять_обхід_провайдера(string text, bool flagged)
        => Assert.Equal(flagged, Patterns.Any(p => p.IsMatch(text)));

    /// <summary>✎ R3 F2 (AC-15): самоперевірка шаблону прямої класифікації.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("var outcome = ScriptRowActivity.Classify(clauses, ColumnText, entryIdText);", true)]
    [InlineData("var clauses = ScriptRowActivity.ClausesFor(script, tableCode, templateCode);", false)]
    public void Шаблон_прямої_класифікації_ловить_виклик(string text, bool flagged)
        => Assert.Equal(flagged, DirectClassify.IsMatch(text));

    /// <summary>
    /// ЗВІТ (не падає до F6, DESIGN §10.5 #3): статус, зашитий в умови методологій поза правилом таблиці, — <c>where … Status</c> у
    /// скриптах, ключі статусу в MatchJson правил відбору, <c>REGFIELD([Land_Status], …)</c> у формулах шаблону. Дані live — у базі
    /// (координатор рахує SQL-ом на копії); тут — те, що лежить у репозиторії (інструменти Land і міграції скриптів).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Звіт_статус_у_where_MatchJson_FormulaDef_поза_правилом_таблиці()
    {
        var root = SolutionRoot();
        var where = new Regex(@"\bwhere\b[^;\n]*\brow\.(Land_)?Status\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        var regField = new Regex(@"REGFIELD\(\s*\[(Land_)?Status\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        var matchJson = new Regex(@"""Land_Status""\s*:", RegexOptions.Compiled);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["where"] = 0, ["REGFIELD"] = 0, ["MatchJson"] = 0 };

        foreach (var directory in ScannedDirectories.Select(d => Path.Combine(root, d)).Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories)
                         .Where(f => f.EndsWith(".ecrs", StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                foreach (var (kind, pattern) in new[] { ("where", where), ("REGFIELD", regField), ("MatchJson", matchJson) })
                {
                    var found = pattern.Count(text);
                    if (found > 0)
                    {
                        counts[kind] += found;
                        output.WriteLine($"{kind}: {relative} ×{found}");
                    }
                }
            }
        }

        output.WriteLine($"Разом: where {counts["where"]}, REGFIELD {counts["REGFIELD"]}, MatchJson {counts["MatchJson"]} (звіт, F6 зробить це падінням).");
        // Звіт не падає на знахідках; падає лише тоді, коли сканувати нема що (каталог інструментів переїхав — звіт збрехав би «0»).
        Assert.True(Directory.Exists(Path.Combine(root, "tools", "land")), "Немає tools/land — звіт про статус у правилах нічого не сканує.");
    }

    private static bool IsComment(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal);
    }

    private static string SolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Немає Ecr.sln.");
    }
}
