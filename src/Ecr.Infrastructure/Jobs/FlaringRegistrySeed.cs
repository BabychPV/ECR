// src/Ecr.Infrastructure/Jobs/FlaringRegistrySeed.cs
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Місце факела AF: код запису, текст AF (ValueMap), суша, TypeReportID, установка (HP/LP).</summary>
/// <param name="Code">Код запису (латиниця, цифри, підкреслення).</param>
/// <param name="AfName">Текст місця, як його пише AF.</param>
/// <param name="Onshore">Суша.</param>
/// <param name="TypeReport">TypeReportID.</param>
/// <param name="Unit">HP/LP.</param>
public sealed record FlaringLocationSeed(string Code, string AfName, bool Onshore, int TypeReport, string Unit);

/// <summary>Слот розподілу LP-аналізаторів: слот, Id потоку джерела, коефіцієнт на кожну версію розподілу.</summary>
/// <param name="Slot">Номер слота.</param>
/// <param name="StreamId">Id потоку джерела складу (<c>LEGACY_ID</c> довідника потоків).</param>
/// <param name="Coefs">Коефіцієнти в порядку <see cref="FlaringRegistrySeed.SplitVersions"/>.</param>
public sealed record FlaringSlotSeed(int Slot, int StreamId, IReadOnlyList<decimal> Coefs);

/// <summary>Версія розподілу LP-аналізаторів: суфікс коду запису і вікно дії.</summary>
/// <param name="Suffix">Суфікс коду запису (<c>S&lt;слот&gt;_&lt;суфікс&gt;</c>; латиниця, цифри).</param>
/// <param name="From">Початок вікна, включно.</param>
/// <param name="To">Кінець вікна, виключно; <c>null</c> — чинна.</param>
public sealed record FlaringSplitVersion(string Suffix, DateOnly From, DateOnly? To);

/// <summary>Закріплення стовпця газу ТОх / постійних суші за потоком.</summary>
/// <param name="Column">Стовпець газу.</param>
/// <param name="Train">Поїзд.</param>
/// <param name="StreamId">Id потоку FLERT (<c>STREAM.LEGACY_ID</c>).</param>
public sealed record FlaringPinSeed(string Column, string Train, int StreamId);

/// <summary>
/// ✎ fx-flert-stream-ids (рішення людини 10.12): рядки довідників факелів — реальні Id потоків джерела, назви місць AF і
/// кейсів — дані замовника, тож у публічному репозиторії їх немає. Вони лежать у локальному каталозі поза git
/// (<see cref="FileName"/> у <see cref="FlaringRegistrySeedSource.DirectoryVariable"/>).
/// ✎ no-hardcode-sources AC-4: версії розподілу (вікна), початок закріплень і позначки кейсів SOR/EOR — теж дані файла, не код.
/// Чого у файлі немає (початок закріплень, позначки, стовпці лише SOR), береться з налаштувань <see cref="FlaringSeedDefaults"/>;
/// файл попереднього формату (коефіцієнти слота полями <c>coef&lt;рік&gt;</c>) читається: кожен рік — версія з 1 січня до
/// 1 січня наступного року з коефіцієнтом (останній — без кінця).
/// </summary>
/// <param name="Locations">Місця факела AF.</param>
/// <param name="CaseSummer">Назва літнього кейсу розподілу (квітень–вересень).</param>
/// <param name="CaseWinter">Назва зимового кейсу розподілу.</param>
/// <param name="Slots">Слоти розподілу LP-аналізаторів.</param>
/// <param name="Pins">Закріплення стовпців.</param>
/// <param name="SplitVersions">Версії розподілу (суфікс коду і вікно) — у порядку коефіцієнтів слота.</param>
/// <param name="PinValidFrom">Початок дії закріплень.</param>
/// <param name="SorMarker">Фрагмент назви кейсу «початок пробігу» (CASE_SOR).</param>
/// <param name="EorMarker">Фрагмент назви кейсу «кінець пробігу» (CASE_EOR).</param>
/// <param name="SorOnlyColumns">Стовпці закріплення без кейсу EOR (лише SOR).</param>
public sealed record FlaringRegistrySeed(
    IReadOnlyList<FlaringLocationSeed> Locations,
    string CaseSummer,
    string CaseWinter,
    IReadOnlyList<FlaringSlotSeed> Slots,
    IReadOnlyList<FlaringPinSeed> Pins,
    IReadOnlyList<FlaringSplitVersion> SplitVersions,
    DateOnly? PinValidFrom,
    string? SorMarker,
    string? EorMarker,
    IReadOnlyList<string>? SorOnlyColumns)
{
    /// <summary>Ім'я файла в локальному каталозі.</summary>
    public const string FileName = "flaring-registry.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.Strict,
    };

    private static readonly Regex LegacyCoef = new(@"^coef(\d{4})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Читає й перевіряє файл; порожні чи неповні частини — відмова з назвою частини.</summary>
    /// <param name="path">Повний шлях до файла.</param>
    /// <param name="defaults">Те, чого у файлі немає; <c>null</c> — нічого.</param>
    /// <exception cref="FlaringRegistrySeedMissingException">Файла немає або він неповний.</exception>
    public static FlaringRegistrySeed Load(string path, FlaringSeedDefaults? defaults = null)
    {
        if (!File.Exists(path))
        {
            throw new FlaringRegistrySeedMissingException(path, "file not found");
        }

        FlaringRegistrySeed? seed;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            seed = node is JsonObject root ? FromLegacy(root).Deserialize<FlaringRegistrySeed>(Json) : node.Deserialize<FlaringRegistrySeed>(Json);
        }
        catch (JsonException ex)
        {
            throw new FlaringRegistrySeedMissingException(path, "not valid JSON: " + ex.Message, ex);
        }

        if (seed is not null && defaults is not null)
        {
            seed = seed with
            {
                PinValidFrom = seed.PinValidFrom ?? defaults.PinValidFrom,
                SorMarker = string.IsNullOrWhiteSpace(seed.SorMarker) ? defaults.SorMarker : seed.SorMarker,
                EorMarker = string.IsNullOrWhiteSpace(seed.EorMarker) ? defaults.EorMarker : seed.EorMarker,
                SorOnlyColumns = seed.SorOnlyColumns ?? defaults.SorOnlyColumns,
            };
        }

        var problem = seed switch
        {
            null => "empty file",
            { Locations: null or { Count: 0 } } => "no locations",
            { Slots: null or { Count: 0 } } => "no slots",
            { Pins: null or { Count: 0 } } => "no pins",
            _ when string.IsNullOrWhiteSpace(seed.CaseSummer) || string.IsNullOrWhiteSpace(seed.CaseWinter) => "no split case names",
            { SplitVersions: null or { Count: 0 } } => "no split versions",
            _ when seed.SplitVersions.Any(v => v is null || string.IsNullOrWhiteSpace(v.Suffix) || (v.To is { } to && to <= v.From))
                => "split version without suffix or with an empty window",
            _ when seed.Slots.Any(s => s?.Coefs is null || s.Coefs.Count != seed.SplitVersions.Count) => "slot coefficients do not match split versions",
            { PinValidFrom: null } => "no pin start date",
            _ when string.IsNullOrWhiteSpace(seed.SorMarker) || string.IsNullOrWhiteSpace(seed.EorMarker) => "no SOR/EOR case markers",
            _ when seed.Locations.Any(l => string.IsNullOrWhiteSpace(l?.Code) || string.IsNullOrWhiteSpace(l.AfName)) => "location without code or AF name",
            _ when seed.Pins.Any(p => string.IsNullOrWhiteSpace(p?.Column) || string.IsNullOrWhiteSpace(p.Train)) => "pin without column or train",
            _ => null,
        };
        return problem is null ? seed! : throw new FlaringRegistrySeedMissingException(path, problem);
    }

    /// <summary>
    /// Попередній формат: без <c>splitVersions</c>, коефіцієнти слота полями <c>coef&lt;рік&gt;</c> → версії за роками
    /// (суфікс — рік, вікно — від 1 січня року до 1 січня наступного наявного року, останнє — без кінця) і <c>coefs</c>.
    /// </summary>
    private static JsonObject FromLegacy(JsonObject root)
    {
        if (root["splitVersions"] is not null || root["slots"] is not JsonArray slots)
        {
            return root;
        }

        var years = slots.OfType<JsonObject>()
            .SelectMany(s => s.Select(p => LegacyCoef.Match(p.Key)).Where(m => m.Success))
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct()
            .Order()
            .ToList();
        if (years.Count == 0)
        {
            return root;
        }

        root["splitVersions"] = new JsonArray([.. years.Select((y, i) => (JsonNode)new JsonObject
        {
            ["suffix"] = y.ToString(CultureInfo.InvariantCulture),
            ["from"] = new DateOnly(y, 1, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["to"] = i + 1 < years.Count ? new DateOnly(years[i + 1], 1, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
        })]);
        foreach (var slot in slots.OfType<JsonObject>().Where(s => s["coefs"] is null))
        {
            var byYear = slot.Select(p => (Match: LegacyCoef.Match(p.Key), p.Value))
                .Where(x => x.Match.Success)
                .ToDictionary(x => int.Parse(x.Match.Groups[1].Value, CultureInfo.InvariantCulture), x => x.Value?.DeepClone());
            if (years.All(byYear.ContainsKey))
            {
                slot["coefs"] = new JsonArray([.. years.Select(y => byYear[y])]);
            }
        }

        return root;
    }
}

/// <summary>
/// ✎ no-hardcode-sources AC-4 (огляд L): те, чого у файлі рядків факелів немає — з налаштувань майданчика
/// (<c>Flert:Sync:Flaring:*</c>); значення у файлі мають перевагу.
/// </summary>
/// <param name="PinValidFrom">Початок дії закріплень.</param>
/// <param name="SorMarker">Фрагмент назви кейсу SOR.</param>
/// <param name="EorMarker">Фрагмент назви кейсу EOR.</param>
/// <param name="SorOnlyColumns">Стовпці закріплення лише з кейсом SOR.</param>
public sealed record FlaringSeedDefaults(DateOnly? PinValidFrom, string? SorMarker, string? EorMarker, IReadOnlyList<string>? SorOnlyColumns)
{
    /// <summary>Ключ: початок дії закріплень (<c>yyyy-MM-dd</c>).</summary>
    public const string PinValidFromKey = "Flert:Sync:Flaring:PinValidFrom";

    /// <summary>Ключ: фрагмент назви кейсу SOR.</summary>
    public const string SorMarkerKey = "Flert:Sync:Flaring:SorMarker";

    /// <summary>Ключ: фрагмент назви кейсу EOR.</summary>
    public const string EorMarkerKey = "Flert:Sync:Flaring:EorMarker";

    /// <summary>Ключ: стовпці лише з кейсом SOR, через кому.</summary>
    public const string SorOnlyColumnsKey = "Flert:Sync:Flaring:SorOnlyColumns";

    /// <summary>З налаштувань; порожнє — немає значення.</summary>
    /// <param name="read">Читач значення за ключем.</param>
    /// <exception cref="ArgumentException">Дата не у форматі <c>yyyy-MM-dd</c>.</exception>
    public static FlaringSeedDefaults From(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var pin = read(PinValidFromKey)?.Trim();
        DateOnly? from = null;
        if (!string.IsNullOrEmpty(pin))
        {
            from = DateOnly.TryParseExact(pin, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : throw new ArgumentException($"{PinValidFromKey}: '{pin}' is not a yyyy-MM-dd date.", nameof(read));
        }

        var columns = (read(SorOnlyColumnsKey) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new FlaringSeedDefaults(
            from,
            NullIfBlank(read(SorMarkerKey)),
            NullIfBlank(read(EorMarkerKey)),
            columns.Length > 0 ? columns : null);
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Де лежить <see cref="FlaringRegistrySeed"/>: явний каталог, інакше змінна середовища, інакше типовий шлях.</summary>
/// <param name="directory">Каталог; <c>null</c> — <see cref="ResolveDirectory"/>.</param>
/// <param name="defaults">Те, чого у файлі немає (налаштування майданчика); <c>null</c> — нічого.</param>
public sealed class FlaringRegistrySeedSource(string? directory = null, FlaringSeedDefaults? defaults = null)
{
    /// <summary>Змінна середовища з каталогом локальних даних поза git.</summary>
    public const string DirectoryVariable = "ECR_FLERT_LEGACY_DIR";

    /// <summary>Типовий каталог, якщо змінну не задано.</summary>
    public const string DefaultDirectory = @"C:\EcrData\flert-legacy";

    /// <summary>Каталог, з якого читається файл.</summary>
    public string Directory { get; } = ResolveDirectory(directory);

    /// <summary>Повний шлях до файла.</summary>
    public string Path => System.IO.Path.Combine(Directory, FlaringRegistrySeed.FileName);

    /// <summary>Явний каталог → <see cref="DirectoryVariable"/> → <see cref="DefaultDirectory"/>.</summary>
    /// <param name="explicitDirectory">Каталог із параметра.</param>
    public static string ResolveDirectory(string? explicitDirectory)
        => !string.IsNullOrWhiteSpace(explicitDirectory) ? explicitDirectory
            : Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } fromEnv ? fromEnv
            : DefaultDirectory;

    /// <summary>Читає файл.</summary>
    /// <exception cref="FlaringRegistrySeedMissingException">Файла немає або він неповний.</exception>
    public FlaringRegistrySeed Load() => FlaringRegistrySeed.Load(Path, defaults);
}

/// <summary>Локального файла рядків довідників факелів немає або він неповний — провізія відмовляє, нічого не створивши.</summary>
public sealed class FlaringRegistrySeedMissingException : Exception
{
    /// <summary>Створює відмову.</summary>
    public FlaringRegistrySeedMissingException()
    {
    }

    /// <summary>Створює відмову.</summary>
    /// <param name="message">Повідомлення.</param>
    public FlaringRegistrySeedMissingException(string message)
        : base(message)
    {
    }

    /// <summary>Створює відмову.</summary>
    /// <param name="message">Повідомлення.</param>
    /// <param name="innerException">Причина.</param>
    public FlaringRegistrySeedMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Створює відмову з шляхом і причиною.</summary>
    /// <param name="path">Шлях до файла.</param>
    /// <param name="reason">Що не так.</param>
    /// <param name="inner">Причина.</param>
    public FlaringRegistrySeedMissingException(string path, string reason, Exception? inner = null)
        : base(
            $"Flaring registries need the local catalog file {path} ({reason}). Real source stream ids and AF names are not in the "
            + $"repository: put {FlaringRegistrySeed.FileName} into the local data folder ({FlaringRegistrySeedSource.DirectoryVariable}) "
            + "and run sgf-provision.",
            inner)
    {
        SeedPath = path;
    }

    /// <summary>Шлях, за яким шукали файл.</summary>
    public string? SeedPath { get; }
}
