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
/// ✎ L-огляд #1286 (MED-2) — що сканується: усе під <c>src/</c> з розширенням <c>.cs</c>, <c>.ts</c>, <c>.tsx</c> (без коментарів),
/// <c>.json</c> (увесь текст) і <c>.sql</c> (без коментарів <c>--</c> і <c>/* */</c>); рядкові літерали лишаються — саме в них коди
/// і живуть. Перенести код із <c>.cs</c> у вбудований <c>.json</c>/<c>.sql</c> — те саме входження, червоне.
/// </para>
/// <para>
/// Винятки зі сканування, кожен з причиною:
/// <list type="bullet">
/// <item><c>/Migrations/</c> — історія схеми EF: незмінна після випуску, правка = нова міграція.</item>
/// <item><c>appsettings*.json</c>, <c>worker.settings.json</c> — конфігурація: саме туди правило посилає коди
/// (<c>SystemRegistries:&lt;роль&gt;</c>, налаштування проєкту); оператор змінює їх без збірки.</item>
/// <item>У <c>Sql/seed/</c> — лише рядки текстів інтерфейсу <c>(N'ключ', N'en|ru|kz', …)</c>: це дані (адміністратор править їх у
/// <c>/admin/ui-strings</c>), код їх не читає як ідентифікатор. Решта сіду (вставки шаблонів, довідників, прав) сканується.</item>
/// <item><c>schema.d.ts</c> (згенерований), <c>e2e/</c>, <c>__tests__/</c>, <c>src/test/</c>, <c>*.test.ts(x)</c> — тести.</item>
/// </list>
/// </para>
/// <para>
/// Обхід склеюванням: префікс коду без хвоста (<c>"LAND_" + x</c>, <c>$"AIR_{x}"</c>, <c>`HSE400_${x}`</c>) — теж код (див.
/// <see cref="CodePattern"/>).
/// </para>
/// <para>
/// ✎ L-огляд #1286 (MED-1): коди структур, які система СТВОРЮЄ сама (таблиці типу дозволу AIR, поля системних довідників складу
/// газу й факелів, ключ дерева НАЕ, вбудований профіль імпорту), — звичайні C#-константи у явному переглянутому списку
/// <see cref="SystemCreated"/> (файл + рядок-якір + причина). Це не baseline: кожен запис — рівно одне входження в якорі; якір
/// зник — запис застарів, червоне. Коди шаблонів/таблиць/рядків/довідників ЗАМОВНИКА в цей список не потрапляють.
/// </para>
/// <para>
/// Храповик: наявні входження — у <c>NoTemplateCodeLiterals.baseline.txt</c> (<c>файл|код|кількість</c>). Нова пара чи ще
/// одне входження — червоне; входжень стало менше — теж червоне, доки рядок не зменшено; сума baseline не вища за стелю
/// (лише спадає). Наприкінці картки no-hardcode-templates baseline порожній.
/// </para>
/// </remarks>
[Trait("Category", "LaneGuard")]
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

    /// <summary>Переглянутий виняток: код, який система створює сама (не шаблон замовника).</summary>
    /// <param name="File">Файл відносно кореня репозиторію.</param>
    /// <param name="Code">Код.</param>
    /// <param name="Anchor">Рядок, що мусить бути у файлі дослівно; дозволене число входжень коду — скільки їх у якорі.</param>
    /// <param name="Reason">Чому це код системи, а не замовника.</param>
    private sealed record SystemCreatedCode(string File, string Code, string Anchor, string Reason);

    /// <summary>
    /// ✎ L-огляд #1286 (MED-1): явний переглянутий список кодів, які система створює сама. Додати запис — видима в рев'ю зміна
    /// з причиною; код шаблону/довідника замовника сюди не додається (його місце — дані: роль, <c>ExportName</c>, налаштування).
    /// </summary>
    private static readonly SystemCreatedCode[] SystemCreated =
    [
        new("src/Ecr.Application/Permits/AirLimits/AirLimitsSchema.cs", "AIR_SOURCES",
            "public const string SourcesTable = \"AIR_SOURCES\";",
            "таблицю джерел типу дозволу AIR створює ProvisionAirLimitsHandler (AirLimitsSchema.WithSourcesTables)"),
        new("src/Ecr.Application/Permits/AirLimits/AirLimitsSchema.cs", "AIR_SOURCE_SUBSTANCES",
            "public const string SubstancesTable = \"AIR_SOURCE_SUBSTANCES\";",
            "таблицю речовин типу дозволу AIR створює ProvisionAirLimitsHandler"),
        new("src/Ecr.Application/RegistryImport/BuiltInImportProfiles.cs", "ERA_TABLE_33",
            "public const string EraTable33Code = \"ERA_TABLE_33\";",
            "вбудований профіль імпорту, який система постачає й відновлює провізією AIR"),
        new("src/Ecr.Application/Registries/Nae/NaeTreeSchema.cs", "NAE_TREE",
            "public const string RegistryCode = \"NAE_TREE\";",
            "код, яким система створює дерево НАЕ (NaeTreeProvisioner); застосунок шукає дерево за роллю nae.tree"),
        new("src/Ecr.Application/Registries/Nae/NaeTreeSchema.cs", "NAE_BUSINESS",
            "public const string BusinessKeyCode = \"NAE_BUSINESS\";",
            "складений ключ, який NaeTreeProvisioner створює на дереві НАЕ"),
        new("src/Ecr.Application/Registries/Flert/FlertCompositionSchema.cs", "STREAM",
            "public const string CaseStream = \"STREAM\";",
            "поле довідника кейсів, яке створює FlertRegistryProvisioner"),
        new("src/Ecr.Application/Registries/Flert/FlertCompositionSchema.cs", "FLERT_ALIASES",
            "public const string CaseFlertAliases = \"FLERT_ALIASES\";",
            "поле довідника кейсів, яке створює FlertRegistryProvisioner (значення-дублі джерела)"),
        new("src/Ecr.Application/Registries/Flert/FlertCompositionSchema.cs", "COMPONENT",
            "public const string RowComponent = \"COMPONENT\";",
            "поле довідника складу газу, яке створює FlertRegistryProvisioner"),
        new("src/Ecr.Infrastructure/Jobs/FlaringRegistryProvisioner.cs", "FLARE_UNIT",
            "private const string FlareUnitField = \"FLARE_UNIT\";",
            "поле довідника місць факелів, яке створює FlaringRegistryProvisioner"),
        new("src/Ecr.Infrastructure/Jobs/FlaringRegistryProvisioner.cs", "STREAM",
            "private const string StreamField = \"STREAM\";",
            "поле-посилання на потік у довідниках розподілу й прив'язки, які створює FlaringRegistryProvisioner"),
        new("src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql", "AIR_SOURCES",
            "ptt.Code = N'AIR_SOURCES'",
            "звітний вид читає системну таблицю джерел типу AIR (SQL не бачить C#-константи)"),
        new("src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql", "AIR_SOURCE_SUBSTANCES",
            "ptt.Code = N'AIR_SOURCE_SUBSTANCES'",
            "звітний вид читає системну таблицю речовин типу AIR"),
        new("src/Ecr.Infrastructure/Persistence/Migrations/FR01FieldRolesData.cs", "AIR_SOURCES",
            "(N''AIR_SOURCES'', N''air.sources'')",
            "integ-permit-field-roles: one-time fill of roles - nothing in an existing database says which table it is"),
        new("src/Ecr.Infrastructure/Persistence/Migrations/FR01FieldRolesData.cs", "AIR_SOURCE_SUBSTANCES",
            "(N''AIR_SOURCE_SUBSTANCES'', N''air.sourceSubstances'')",
            "integ-permit-field-roles: one-time fill of roles"),
    ];

    /// <summary>
    /// ✎ L-огляд #1286 (MED-2): кожна форма обходу червона, переглянутий системний код — зелений. Синтетичний текст іде через ту
    /// саму функцію, що й обхід <c>src/</c> (<see cref="Verdict"/>), — разом із вибором області сканування.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Acceptance", "AC-3")]
    public void Обхід_через_json_sql_склеювання_й_інтерполяцію_червоний_системний_код_зелений()
    {
        // Літерал у вбудованому .json — червоне.
        AssertRed("src/Ecr.Application/X/names.json", "{ \"k\": \"LAND_X\" }", "LAND_X");

        // Літерал у .sql — червоне; той самий код у коментарі (з апострофом перед ним) — ні.
        AssertRed("src/Ecr.Infrastructure/Persistence/Sql/05-x.sql",
            "-- don't: HSE400\nSELECT 1 FROM t WHERE c = N'LAND_X'; /* FG_Y */", "LAND_X");
        Assert.Equal(["LAND_X"], Verdict(new() { ["src/Ecr.Infrastructure/Persistence/Sql/05-x.sql"] =
            "-- don't: HSE400\nSELECT 1 FROM t WHERE c = N'LAND_X'; /* FG_Y */" }, []).Codes);

        // Сід: вставка шаблону з кодом — червоне; рядок тексту інтерфейсу (дані /admin/ui-strings) — ні.
        AssertRed("src/Ecr.Infrastructure/Persistence/Sql/seed/features/X-y.sql",
            "INSERT INTO cfg.TemplateDef (Code) VALUES (N'HSE400');", "HSE400");
        Assert.Empty(Verdict(new() { ["src/Ecr.Infrastructure/Persistence/Sql/seed/features/X-y.sql"] =
            "    (N'help.x', N'en', N'Template HSE400 reads FLERT', 1)," }, []).Violations);

        // Склеювання й інтерполяція префікса — червоне (C# і TS).
        AssertRed("src/Ecr.Application/X.cs", "var c = \"LAND_\" + x;", "LAND_");
        AssertRed("src/Ecr.Application/X.cs", "var c = $\"AIR_{x}\";", "AIR_");
        AssertRed("src/Ecr.Web/src/x.ts", "const c = `HSE400_${x}`;", "HSE400_");

        // Конфігурація — поза скануванням (причина — у remarks).
        Assert.Empty(Verdict(new() { ["src/Ecr.Api/appsettings.json"] = "{ \"nae.tree\": \"NAE_TREE\" }" }, []).Violations);

        // Переглянутий системний код у своєму якорі — зелене.
        SystemCreatedCode[] allow = [new("src/A.cs", "STREAM", "private const string StreamField = \"STREAM\";", "test")];
        const string Declared = "class A { private const string StreamField = \"STREAM\"; void M() => Use(StreamField); }";
        Assert.Empty(Verdict(new() { ["src/A.cs"] = Declared }, allow).Violations);

        // Той самий код ще й літералом поза якорем — червоне.
        Assert.NotEmpty(Verdict(new() { ["src/A.cs"] = Declared + " var s = \"STREAM\";" }, allow).Violations);

        // Якір зник (константу перейменовано/прибрано) — запис застарів, червоне.
        Assert.Contains(Verdict(new() { ["src/A.cs"] = "class A { }" }, allow).Violations,
            v => v.Contains("застар", StringComparison.Ordinal));

        // Дозвіл діє лише у своєму файлі.
        Assert.NotEmpty(Verdict(new() { ["src/B.cs"] = Declared }, allow).Violations);
    }

    /// <summary>
    /// integ-source-doc-reader-generic (Q1): a new migration is scanned (a code in it is red); a listed historical migration is not,
    /// and every listed file still exists and still holds a code (the list only shrinks).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public void Historical_migrations_list_holds_only_files_with_codes()
    {
        AssertRed("src/Ecr.Infrastructure/Persistence/Migrations/29990101000000_New.cs",
            "migrationBuilder.Sql(\"UPDATE cfg.Template SET X = 1 WHERE Code = N'HSE400'\");", "HSE400");

        var folder = Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Migrations");
        Assert.All(HistoricalMigrations, name =>
        {
            var relative = $"src/Ecr.Infrastructure/Persistence/Migrations/{name}";
            var path = Path.Combine(folder, name);
            Assert.True(File.Exists(path), $"{relative}: listed in HistoricalMigrations but missing - remove the entry.");
            Assert.False(InScope(relative));
            Assert.True(AllCodes(relative, File.ReadAllText(path)).Any(), $"{relative}: holds no code any more - remove the entry.");
        });
    }

    private static void AssertRed(string file, string text, string code)
    {
        var (violations, codes) = Verdict(new() { [file] = text }, []);
        Assert.Contains(code, codes);
        Assert.Contains(violations, v => v.Contains($"{file}|{code}", StringComparison.Ordinal));
    }

    /// <summary>Вердикт сторожа на наборі файлів: область сканування → входження → переглянутий список → храповик (baseline 0).</summary>
    private static (List<string> Violations, List<string> Codes) Verdict(
        Dictionary<string, string> files, IReadOnlyList<SystemCreatedCode> allow)
    {
        var found = Find(files.Select(f => (f.Key, (Func<string>)(() => f.Value))), out _);
        var codes = found.Keys.Select(k => k[(k.LastIndexOf('|') + 1)..]).Distinct().ToList();
        var violations = ApplySystemCreated(found, f => files.GetValueOrDefault(f), allow);
        violations.AddRange(Compare(found, new Dictionary<string, int>(StringComparer.Ordinal), 0));
        return (violations, codes);
    }

    /// <summary>
    /// Віднімає переглянуті системні коди від знайденого. Порушення: якоря немає у файлі (запис застарів) або входжень менше,
    /// ніж у якорі (константа вже не літерал). Більше входжень, ніж у якорі, лишається у <paramref name="found"/> — і храповик
    /// його ловить.
    /// </summary>
    private static List<string> ApplySystemCreated(
        Dictionary<string, int> found, Func<string, string?> read, IReadOnlyList<SystemCreatedCode> allow)
    {
        var result = new List<string>();
        foreach (var entry in allow)
        {
            var key = $"{entry.File}|{entry.Code}";
            var text = read(entry.File);
            var inAnchor = AllCodes(entry.File, entry.Anchor).Count(c => c == entry.Code);
            if (text is null || !text.Contains(entry.Anchor, StringComparison.Ordinal) || inAnchor == 0
                || found.GetValueOrDefault(key) < inAnchor)
            {
                result.Add($"Запис SystemCreated застарів: {key} — у файлі немає якоря «{entry.Anchor}» (прибери або виправ запис).");
                continue;
            }

            var left = found[key] - inAnchor;
            if (left == 0)
            {
                found.Remove(key);
            }
            else
            {
                found[key] = left;
            }
        }

        return result;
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
        var files = SourceTree.Walk(Path.Combine(SourceTree.Root, "src"))
            .Select(f => (Relative: Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), Full: f))
            .ToList();
        var found = Find(files.Select(f => (f.Relative, (Func<string>)(() => File.ReadAllText(f.Full)))), out var scannedFiles);
        var allowViolations = ApplySystemCreated(found, Read, SystemCreated);

        // ✎ PR11: baseline порожній, тож «нічого не знайдено» — норма; доказ, що обхід src/ живий, — кількість файлів.
        Assert.True(scannedFiles > 500, $"Сканування переглянуло лише {scannedFiles} файлів — перевір обхід src/.");

        // ✎ L-огляд #1286: обхід бачить .json і .sql (і сід поза текстами інтерфейсу).
        Assert.Contains(files, f => InScope(f.Relative) && f.Relative.EndsWith(".json", StringComparison.Ordinal));
        Assert.Contains(files, f => InScope(f.Relative) && f.Relative.Contains("/Sql/seed/", StringComparison.Ordinal));
        Assert.True(allowViolations.Count == 0, string.Join(Environment.NewLine, allowViolations));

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

    /// <summary>Кількість входжень <c>файл|код</c> у файлах області сканування.</summary>
    private static Dictionary<string, int> Find(IEnumerable<(string Relative, Func<string> Text)> files, out int scannedFiles)
    {
        scannedFiles = 0;
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (relative, text) in files)
        {
            if (!InScope(relative))
            {
                continue;
            }

            scannedFiles++;
            foreach (var code in AllCodes(relative, text()))
            {
                var key = $"{relative}|{code}";
                result[key] = result.GetValueOrDefault(key) + 1;
            }
        }

        return result;
    }

    private static string? Read(string relative)
    {
        var full = Path.Combine(SourceTree.Root, relative);
        return File.Exists(full) ? File.ReadAllText(full) : null;
    }

    /// <summary>Чи файл — код, що сканується (не дані, не згенероване, не тест).</summary>
    private static bool InScope(string relative)
    {
        if (!(relative.EndsWith(".cs", StringComparison.Ordinal)
              || relative.EndsWith(".ts", StringComparison.Ordinal)
              || relative.EndsWith(".tsx", StringComparison.Ordinal)
              || relative.EndsWith(".json", StringComparison.Ordinal)
              || relative.EndsWith(".sql", StringComparison.Ordinal)))
        {
            return false;
        }

        // Конфігурація — місце, куди правило й посилає коди (remarks).
        var name = relative[(relative.LastIndexOf('/') + 1)..];
        if ((name.StartsWith("appsettings", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
            || name == "worker.settings.json")
        {
            return false;
        }

        // integ-source-doc-reader-generic (Q1): applied migrations are history and are not edited; only the ones that already
        // hold codes are listed (HistoricalMigrations). Any other migration - every new one - is scanned like code.
        if (relative.Contains("/Migrations/", StringComparison.Ordinal) && HistoricalMigrations.Contains(name))
        {
            return false;
        }

        string[] excludedParts = ["/e2e/", "/__tests__/", "/src/test/"];
        return !excludedParts.Any(p => relative.Contains(p, StringComparison.Ordinal))
               && !relative.EndsWith("schema.d.ts", StringComparison.Ordinal)
               && !relative.EndsWith(".test.ts", StringComparison.Ordinal)
               && !relative.EndsWith(".test.tsx", StringComparison.Ordinal);
    }

    /// <summary>
    /// integ-source-doc-reader-generic (Q1, coordinator 21.12: applied migrations are not edited): migration files that were applied
    /// with template, table or row codes in them. Closed list - a new migration with a code is red; an entry whose file no longer
    /// holds a code is red too (<see cref="Historical_migrations_list_holds_only_files_with_codes"/>).
    /// </summary>
    private static readonly HashSet<string> HistoricalMigrations = new(StringComparer.Ordinal)
    {
        "20261116202423_B151TemplateSingleDocumentPerProject.cs",
        "20261126153529_B14TemplateYearEditWindow.cs",
        "20261216182108_NH11RowCalculationRole.cs",
        "NH01ExportNamesData.cs",
        "SourceBindingDropSql.Migration.cs",
    };

    /// <summary>Коди в C#-тексті без коментарів, у порядку першої появи, без повторів.</summary>
    private static List<string> Codes(string text) => AllCodes("src/X.cs", text).Distinct().ToList();

    /// <summary>
    /// Усі входження кодів у тексті (з повторами): <c>.json</c> — увесь текст; <c>.sql</c> — без коментарів, а в сіді ще й без
    /// рядків текстів інтерфейсу; решта — без коментарів C#/TS.
    /// </summary>
    private static IEnumerable<string> AllCodes(string relative, string text)
    {
        var code = relative.EndsWith(".json", StringComparison.Ordinal) ? text
            : relative.EndsWith(".sql", StringComparison.Ordinal)
                ? SqlCodeOnly(relative.Contains("/Sql/seed/", StringComparison.Ordinal) ? UiStringRow().Replace(text, "") : text)
                : CodeOnly(text);
        return Token().Matches(code).Select(m => m.Value).Where(t => CodePattern().IsMatch(t));
    }

    [GeneratedRegex("[A-Za-z0-9_]+")]
    private static partial Regex Token();

    /// <summary>Рядок тексту інтерфейсу в сіді: <c>(N'ключ', N'en|ru|kz', …</c> до кінця рядка.</summary>
    [GeneratedRegex(@"^[ \t]*\(N'[^'\r\n]*',[ \t]*N'(?:en|ru|kz)',.*$", RegexOptions.Multiline)]
    private static partial Regex UiStringRow();

    /// <summary>SQL без коментарів <c>--</c> і <c>/* */</c>; рядки <c>'…'</c> лишаються (у них <c>--</c> — не коментар).</summary>
    private static string SqlCodeOnly(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\'')
            {
                var end = text.IndexOf('\'', i + 1);
                end = end < 0 ? text.Length - 1 : end;
                result.Append(text, i, end - i + 1);
                i = end + 1;
                continue;
            }

            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                result.Append('\n', text.AsSpan(i, end - i).Count('\n'));
                i = end;
                continue;
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }

    /// <summary>
    /// Коди замовника: префікси шаблонів/довідників/таблиць (<c>LAND_</c>, <c>HSE400</c>, <c>FG_</c>, <c>AIR_</c>, <c>NAE_</c>,
    /// <c>FLARE_</c>, <c>GAS_</c>, <c>STREAM…</c>), коди системних довідників складу (<c>STREAM</c>, <c>COMPONENT</c>),
    /// рядок-формула <c>F_…</c> і адреси рядків старих книг (<c>S3_9</c>, <c>T7_00</c>). Регістр значущий: ідентифікатори
    /// коду (<c>Hse400Reader</c>, <c>streamCase</c>) — не коди. ✎ L-огляд #1286: хвіст після префікса може бути порожнім —
    /// <c>"LAND_" + x</c> і <c>$"AIR_{x}"</c> дають токен <c>LAND_</c>/<c>AIR_</c>, і це теж код.
    /// </summary>
    [GeneratedRegex(@"^(?:(?:LAND|FLERT|FG|LPG|LP|ERA|AIR|NAE|TOX|FLARE|GAS|STREAM|HSE\d{3})_[A-Za-z0-9_]*|HSE\d{3}|FLERT|STREAM|COMPONENT|F_[A-Za-z0-9_]*|[ST]\d+[a-z]?_\d+)$")]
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
