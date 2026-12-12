// tools/Ecr.MethodologyScriptMigration/Flaring/FlertMethodologies.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.MethodologyScriptMigration.Flaring;

/// <summary>Розрахунок факелів FLERT як окрема сутність (DESIGN-pi-composition-methodology v2, L2): суб'єкт і його джерело.</summary>
/// <param name="Code">Код суб'єкта = код методології (FLERT_INT_SG…).</param>
/// <param name="Name">Назва для екрана.</param>
/// <param name="Grain">Зернистість рядка.</param>
/// <param name="Key">Колонки ключа рядка через <c>;</c>.</param>
/// <param name="Date">Колонка дати рядка (вибір версії, довідник на дату).</param>
/// <param name="UsesHse400">Скрипт читає склад HSE400 (<c>DOCVALUE</c>) — суб'єкту потрібен проєкт документа HSE400.</param>
/// <param name="Columns">Колонки, які дає запит.</param>
/// <param name="Query">Запит рядків періоду (<c>@PeriodStart</c> включно, <c>@PeriodEnd</c> виключно).</param>
public sealed record FlertSubject(
    string Code, string Name, CalcSubjectGrain Grain, string Key, string Date, bool UsesHse400, IReadOnlyList<string> Columns, string Query);

/// <summary>Версія методології суб'єкта: згенерований текст скрипта, чинний від дати.</summary>
/// <param name="Code">Код методології.</param>
/// <param name="EffectiveFrom">Від якої дати чинна (межі вікон формул старої системи).</param>
/// <param name="Text">Текст скрипта (LF).</param>
public sealed record FlertScriptVersion(string Code, DateOnly EffectiveFrom, string Text)
{
    /// <summary>Ім'я файлу без розширення: <c>&lt;КОД&gt;@&lt;рррр-мм-дд&gt;</c> (ключ маніфесту паритету).</summary>
    public string Name => string.Create(CultureInfo.InvariantCulture, $"{Code}@{EffectiveFrom:yyyy-MM-dd}");
}

/// <summary>Запис маніфесту <c>parity-verified.json</c> каталогу: текст скрипта (SHA-256) і чим він звірений зі старою системою.</summary>
/// <param name="Script">Ім'я версії (<see cref="FlertScriptVersion.Name"/>).</param>
/// <param name="Sha256">SHA-256 тексту (<c>ScriptCompiler.Hash</c>, hex нижнім регістром).</param>
/// <param name="Evidence">Доказ: місяці паритету (FlertParityTests на реальних витягах) — 0 розбіжних рядків.</param>
/// <param name="Months">✎ fx-calc-subject-followups AC-9: місяці звірки (<c>рррр-мм</c>); порожньо — запис старого формату.</param>
/// <param name="Rows">✎ AC-9: скільки рядків джерела звірено (0 розбіжних); <c>null</c> — запис старого формату.</param>
public sealed record FlertParityEvidence(string Script, string Sha256, string Evidence, IReadOnlyList<string>? Months = null, int? Rows = null)
{
    /// <summary>Доказ звірки для звіту провізії: місяці й рядки, а не лише прапор; старий запис без них — з попередженням.</summary>
    public string Describe()
        => Months is { Count: > 0 } months && Rows is { } rows
            ? string.Create(CultureInfo.InvariantCulture, $"months {string.Join(", ", months)}, {rows} rows compared; {Evidence}")
            : $"WARNING: manifest entry has no months/rows (old format) — re-run parity and record them; {Evidence}";
}

/// <summary>Каталогу FLERT немає чи він неповний: провізія й тести не працюють «з нічого».</summary>
public sealed class FlertCatalogMissingException : InvalidOperationException
{
    /// <summary>Порожній конструктор.</summary>
    public FlertCatalogMissingException()
    {
    }

    /// <summary>Повідомлення.</summary>
    /// <param name="message">Що бракує і як це виправити.</param>
    public FlertCatalogMissingException(string message)
        : base(message)
    {
    }

    /// <summary>Повідомлення й причина.</summary>
    /// <param name="message">Що бракує.</param>
    /// <param name="inner">Причина.</param>
    public FlertCatalogMissingException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Каталог розрахунків факелів FLERT у ТЕЦІ ПОЗА git (рішення людини 10.12: формули й константи старої системи — дані замовника,
/// у публічний репозиторій не йдуть): <c>flert-subjects.json</c>, згенеровані <c>scripts/*.ecrs</c>
/// (<c>tools/flert/gen_flert_methodologies.py</c> з AF_Formulas/AF_Constants тієї ж теки) і маніфест <c>parity-verified.json</c>.
/// У збірку нічого не вбудовано; у репозиторії — лише вигаданий каталог <c>tools/flert/example</c> для CI.
/// </summary>
public sealed class FlertCatalog
{
    /// <summary>Файл суб'єктів каталогу.</summary>
    public const string SubjectsFile = "flert-subjects.json";

    /// <summary>Маніфест паритету каталогу (необов'язковий: немає — жодна версія не вважається звіреною).</summary>
    public const string ManifestFile = "parity-verified.json";

    /// <summary>Тека згенерованих скриптів.</summary>
    public const string ScriptsFolder = "scripts";

    private FlertCatalog(
        string directory, IReadOnlyList<FlertSubject> subjects, IReadOnlyList<FlertScriptVersion> versions, IReadOnlyList<FlertParityEvidence> verified,
        bool isFictional)
    {
        IsFictional = isFictional;
        Directory = directory;
        Subjects = subjects;
        Versions = versions;
        ParityVerified = verified;
    }

    /// <summary>Тека каталогу.</summary>
    public string Directory { get; }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-14: вигаданий каталог (<c>"fictional": true</c> у <see cref="SubjectsFile"/>, як
    /// <c>tools/flert/example</c>) — лише для тестів: <c>flert-provision</c> поза тестами його не публікує.
    /// </summary>
    public bool IsFictional { get; }

    /// <summary>Суб'єкти в порядку каталогу.</summary>
    public IReadOnlyList<FlertSubject> Subjects { get; }

    /// <summary>Усі версії всіх методологій (за кодом, далі за датою).</summary>
    public IReadOnlyList<FlertScriptVersion> Versions { get; }

    /// <summary>
    /// Маніфест паритету: які тексти скриптів звірено зі старою системою. Публікація (<c>testsPassed</c>) — лише для них;
    /// <c>FlertParityTests</c> тримає маніфест рівним скриптам каталогу.
    /// </summary>
    public IReadOnlyList<FlertParityEvidence> ParityVerified { get; }

    /// <summary>
    /// Читає каталог із теки. Немає теки, <see cref="SubjectsFile"/> чи скрипта для котрогось суб'єкта — <see cref="FlertCatalogMissingException"/>
    /// з іменем теки й командою генератора.
    /// </summary>
    /// <param name="directory">Тека каталогу.</param>
    public static FlertCatalog Load(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var full = Path.GetFullPath(directory);
        if (!System.IO.Directory.Exists(full))
        {
            throw Missing(full, "the folder does not exist");
        }

        var subjectsPath = Path.Combine(full, SubjectsFile);
        if (!File.Exists(subjectsPath))
        {
            throw Missing(full, $"{SubjectsFile} is missing");
        }

        var subjectsText = File.ReadAllText(subjectsPath);
        var subjects = LoadSubjects(subjectsText);
        var scripts = Path.Combine(full, ScriptsFolder);
        var versions = System.IO.Directory.Exists(scripts) ? LoadVersions(scripts) : [];
        var without = subjects.Where(s => !versions.Any(v => v.Code == s.Code)).Select(s => s.Code).ToList();
        if (without.Count > 0)
        {
            throw Missing(full, $"no generated script for {string.Join(", ", without)} in {ScriptsFolder}/");
        }

        var manifestPath = Path.Combine(full, ManifestFile);
        var verified = File.Exists(manifestPath) ? LoadVerified(File.ReadAllText(manifestPath)) : [];
        return new FlertCatalog(full, subjects, versions, verified, IsFictionalText(subjectsText));
    }

    /// <summary>Доказ паритету саме цього тексту версії або <c>null</c> (текст не звірявся чи змінився після звірки).</summary>
    /// <param name="version">Версія скрипта.</param>
    /// <param name="sha256">Хеш її тексту (hex нижнім регістром).</param>
    public FlertParityEvidence? EvidenceFor(FlertScriptVersion version, string sha256)
    {
        ArgumentNullException.ThrowIfNull(version);
        return ParityVerified.FirstOrDefault(e => e.Script == version.Name && string.Equals(e.Sha256, sha256, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Версії однієї методології за датою.</summary>
    /// <param name="code">Код методології.</param>
    public IReadOnlyList<FlertScriptVersion> VersionsOf(string code)
        => [.. Versions.Where(v => string.Equals(v.Code, code, StringComparison.Ordinal)).OrderBy(v => v.EffectiveFrom)];

    /// <summary>Версія, чинна на дату рядка (як <c>CalcSubjectEvaluator.VersionOn</c>): остання, що почалася не пізніше.</summary>
    /// <param name="code">Код методології.</param>
    /// <param name="date">Дата рядка.</param>
    public FlertScriptVersion? VersionOn(string code, DateOnly date)
        => VersionsOf(code).LastOrDefault(v => v.EffectiveFrom <= date);

    private static FlertCatalogMissingException Missing(string directory, string what)
        => new($"FLERT catalog «{directory}»: {what}. The catalog is customer data kept OUTSIDE git ({FlertMethodologies.DirectoryVariable}, "
               + $"default {FlertMethodologies.DefaultDirectory}, or --catalog): put af_formulas.txt, af_constants.txt and {SubjectsFile} there "
               + "and run: python -X utf8 tools/flert/gen_flert_methodologies.py --dir <catalog>.");

    private static bool IsFictionalText(string text)
    {
        using var json = JsonDocument.Parse(text);
        return json.RootElement.TryGetProperty("fictional", out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    private static List<FlertSubject> LoadSubjects(string text)
    {
        using var json = JsonDocument.Parse(text);
        return [.. json.RootElement.GetProperty("subjects").EnumerateArray().Select(s => new FlertSubject(
            s.GetProperty("code").GetString()!,
            s.GetProperty("name").GetString()!,
            Enum.Parse<CalcSubjectGrain>(s.GetProperty("grain").GetString()!),
            s.GetProperty("key").GetString()!,
            s.GetProperty("date").GetString()!,
            s.GetProperty("hse400").GetBoolean(),
            [.. s.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)],
            s.GetProperty("query").GetString()!))];
    }

    private static List<FlertParityEvidence> LoadVerified(string text)
    {
        using var json = JsonDocument.Parse(text);
        return [.. json.RootElement.GetProperty("verified").EnumerateArray().Select(e => new FlertParityEvidence(
            e.GetProperty("script").GetString()!,
            e.GetProperty("sha256").GetString()!,
            e.GetProperty("evidence").GetString()!,
            e.TryGetProperty("months", out var months) ? [.. months.EnumerateArray().Select(m => m.GetString()!)] : null,
            e.TryGetProperty("rows", out var rows) ? rows.GetInt32() : null))];
    }

    private static List<FlertScriptVersion> LoadVersions(string scripts)
    {
        var found = new List<FlertScriptVersion>();
        foreach (var path in System.IO.Directory.GetFiles(scripts, "*.ecrs").Order(StringComparer.Ordinal))
        {
            // <КОД>@<рррр-мм-дд>.ecrs
            var name = Path.GetFileNameWithoutExtension(path);
            var at = name.IndexOf('@', StringComparison.Ordinal);
            if (at <= 0 || !DateOnly.TryParseExact(name[(at + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
            {
                throw new FlertCatalogMissingException($"FLERT catalog script «{path}»: the name is not <CODE>@<yyyy-mm-dd>.ecrs.");
            }

            found.Add(new FlertScriptVersion(name[..at], from, File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal)));
        }

        return [.. found.OrderBy(v => v.Code, StringComparer.Ordinal).ThenBy(v => v.EffectiveFrom)];
    }
}

/// <summary>Спільне для каталогів FLERT: тека за замовчуванням, група методологій, база старої системи в запитах.</summary>
public static class FlertMethodologies
{
    /// <summary>Група методологій на екрані.</summary>
    public const string Group = "FLERT";

    /// <summary>Змінна середовища з текою каталогу (ПОЗА git).</summary>
    public const string DirectoryVariable = "ECR_FLERT_LEGACY_DIR";

    /// <summary>Тека каталогу за замовчуванням.</summary>
    public const string DefaultDirectory = @"C:\EcrData\flert-legacy";

    /// <summary>Місце бази старої системи в запитах суб'єктів (<c>flert-subjects.json</c>); підставляє <see cref="QueryFor"/>.</summary>
    public const string LegacyDbPlaceholder = "{LegacyDb}";

    /// <summary>Типова база старої системи (таблиці <c>AF_Flarings*</c>).</summary>
    public const string DefaultLegacyDb = "ECR";

    /// <summary>Тека каталогу: явна (<c>--catalog</c>), інакше <see cref="DirectoryVariable"/>, інакше <see cref="DefaultDirectory"/>.</summary>
    /// <param name="explicitDirectory">Явна тека або <c>null</c>.</param>
    public static string ResolveDirectory(string? explicitDirectory)
        => explicitDirectory is { Length: > 0 }
            ? explicitDirectory
            : Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } dir ? dir : DefaultDirectory;

    /// <summary>Запит суб'єкта з базою старої системи на місці <see cref="LegacyDbPlaceholder"/>.</summary>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="legacyDb">Ім'я бази: лише літери, цифри, <c>_</c> (стає ідентифікатором у <c>[…]</c>).</param>
    public static string QueryFor(FlertSubject subject, string legacyDb)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (!IsLegacyDbName(legacyDb))
        {
            throw new ArgumentException($"Ім'я бази «{legacyDb}» недопустиме: лише літери, цифри й _.", nameof(legacyDb));
        }

        return subject.Query.Replace(LegacyDbPlaceholder, legacyDb, StringComparison.Ordinal);
    }

    /// <summary>Чи придатне ім'я бази для підстановки в запит.</summary>
    /// <param name="legacyDb">Ім'я.</param>
    public static bool IsLegacyDbName(string? legacyDb)
        => !string.IsNullOrEmpty(legacyDb) && legacyDb.Length <= 128 && legacyDb.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
