// src/Ecr.Application/Calculations/Package/ExportMethodologyPackageHandler.cs
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Package;

/// <summary>Файл пакета методологій.</summary>
/// <param name="Content">JSON пакета (UTF-8).</param>
/// <param name="FileBaseName">Основа імені файлу.</param>
/// <param name="Sha256">SHA-256 вмісту (той самий, що в журналі безпеки).</param>
public sealed record MethodologyPackageFile(byte[] Content, string FileBaseName, string Sha256);

/// <summary>
/// <c>POST /api/v1/methodologies/package/export</c>: пакет <c>ecr-methodology-package</c> v2 - вибрані скриптові версії
/// методологій одним файлом, без ідентифікаторів бази. Право <c>Calculation.View</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Усе або нічого: невідома версія, версія не на скрипті, порожній скрипт або дві версії однієї методології -
/// відмова всього експорту. Частковий пакет мовчки переніс би не те, що людина вибрала.
/// </para>
/// <para>
/// ⚠ Бібліотеки (<c>import</c> у тексті скрипта) додаються самі (<c>includeLibraries</c>, типово так) - тією версією, яку
/// бачить компілятор для вибраної версії. Бібліотеку, якої немає чи яка не на скрипті, пакет не несе: про це каже
/// <c>warnings</c> пакета, а імпорт покаже ще раз.
/// </para>
/// <para>
/// ⚠ Не переносяться правила застосування й обов'язкові вхідні колонки (вони посилаються на колонки шаблонів цієї
/// інсталяції) і фільтр активності рядків (посилається на довідник). Пакет несе лише їхні лічильники - імпорт попереджає.
/// </para>
/// </remarks>
public sealed class ExportMethodologyPackageHandler(
    IMethodologyDraftStore drafts,
    IRegistryStore registries,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право (`02-contracts.md` §9): те саме, що на читання скрипта.</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string ExportedEventType = "MethodologyPackageExported";

    /// <summary>Розширення файлу пакета (без крапки).</summary>
    public const string FileExtension = "ecr-methodology.json";

    /// <summary>Тип вмісту відповіді.</summary>
    public const string ContentType = "application/json";

    /// <summary>Опції серіалізації пакета: camelCase, з відступами, кирилиця як є (файл читає й людина).</summary>
    public static JsonSerializerOptions SerializerOptions { get; } = CreateOptions();

    /// <summary>Будує пакет, пише подію журналу безпеки й віддає файл.</summary>
    /// <param name="request">Вибрані версії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-CALC-0404</c>: версії немає.</exception>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>: порожній вибір, забагато, не скрипт, дубль методології.</exception>
    public async Task<MethodologyPackageFile> HandleAsync(MethodologyPackageExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var ids = (request.VersionIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
        {
            throw Invalid("err.ECR-CALC-0422.methodologyPackageNothingSelected", "No methodology versions were selected for export.");
        }

        if (ids.Count > MethodologyPackageLimits.MaxMethodologies)
        {
            throw MethodologyPackageLimits.Exceeded("methodologies", ids.Count, MethodologyPackageLimits.MaxMethodologies);
        }

        var all = await drafts.ListWithVersionsAsync([], ct).ConfigureAwait(false);
        var byVersion = all
            .SelectMany(m => m.Versions.Select(v => (Methodology: m, Version: v)))
            .ToDictionary(x => x.Version.Id);
        var byCode = all.ToDictionary(m => m.Code, StringComparer.OrdinalIgnoreCase);

        var chosen = new List<(Methodology Methodology, MethodologyVersion Version, bool AsLibrary)>();
        foreach (var id in ids)
        {
            if (!byVersion.TryGetValue(id, out var found))
            {
                throw new NotFoundException(
                    "ECR-CALC-0404",
                    $"Версії методології {id} не існує.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-CALC-0404.version",
                        ["methodologyVersionId"] = id.ToString(CultureInfo.InvariantCulture),
                    });
            }

            chosen.Add((found.Methodology, found.Version, false));
        }

        var twice = chosen.GroupBy(c => c.Methodology.Id).Where(g => g.Count() > 1).Select(g => g.First().Methodology.Code).ToList();
        if (twice.Count > 0)
        {
            throw Invalid(
                "err.ECR-CALC-0422.methodologyPackageDuplicate",
                $"One version per methodology: {string.Join(", ", twice)}.",
                ("codes", string.Join(", ", twice)));
        }

        var notScript = chosen.Where(c => !IsExportable(c.Version)).Select(c => $"{c.Methodology.Code} {c.Version.Version}").ToList();
        if (notScript.Count > 0)
        {
            throw Invalid(
                "err.ECR-CALC-0422.methodologyPackageNotScript",
                $"Only script versions with text are exported: {string.Join(", ", notScript)}.",
                ("versions", string.Join(", ", notScript)));
        }

        var warnings = new List<MethodologyPackageIssueDto>();
        if (request.IncludeLibraries ?? true)
        {
            AddLibraries(chosen, byCode, warnings);
        }

        var items = new List<MethodologyScriptPackageItemDto>(chosen.Count);
        foreach (var (methodology, version, asLibrary) in chosen
                     .OrderBy(c => c.Methodology.Kind == MethodologyKind.Library ? 0 : 1)
                     .ThenBy(c => c.Methodology.Code, StringComparer.OrdinalIgnoreCase))
        {
            items.Add(await MapAsync(methodology, version, asLibrary, warnings, ct).ConfigureAwait(false));
        }

        var now = clock.UtcNow;
        var package = new MethodologyScriptPackageDto(
            MethodologyPackageLimits.FormatName, MethodologyPackageLimits.FormatVersion, now, ProductVersion, items)
        {
            Warnings = warnings,
        };
        var content = JsonSerializer.SerializeToUtf8Bytes(package, SerializerOptions);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                now,
                ExportedEventType,
                TargetUserId: null,
                TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    methodologies = items.Select(i => new { code = i.Code, version = i.Content!.Version, library = i.IncludedAsLibrary }),
                    sha256,
                    bytes = content.Length,
                    warnings = warnings.Count,
                }),
                currentUser.UserId ?? 0,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        var explicitItems = items.Where(i => !i.IncludedAsLibrary).ToList();
        var baseName = explicitItems.Count == 1
            ? $"{explicitItems[0].Code}-{explicitItems[0].Content!.Version}"
            : string.Create(CultureInfo.InvariantCulture, $"methodologies-{now:yyyyMMdd-HHmm}");

        return new MethodologyPackageFile(content, ExportFileName.Sanitize(baseName, "methodologies"), sha256);
    }

    /// <summary>Чи можна вивантажити версію: рушій - скрипт, і текст є.</summary>
    /// <param name="version">Версія.</param>
    public static bool IsExportable(MethodologyVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Engine == MethodologyEngine.Script && !string.IsNullOrWhiteSpace(version.ScriptText);
    }

    /// <summary>Імена бібліотек, які просить текст скрипта (<c>import</c>), у порядку появи.</summary>
    /// <param name="text">Текст.</param>
    /// <param name="numericMode">Режим арифметики версії.</param>
    /// <param name="isLibrary">Чи це бібліотека.</param>
    public static IReadOnlyList<string> RequestedImports(string text, NumericMode numericMode, bool isLibrary)
    {
        ArgumentNullException.ThrowIfNull(text);

        var requested = new List<string>();
        ScriptCompiler.Compile(
            text,
            new ScriptCompileOptions(numericMode, isLibrary, name =>
            {
                if (!requested.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    requested.Add(name);
                }

                return null;
            }));
        return requested;
    }

    private void AddLibraries(
        List<(Methodology Methodology, MethodologyVersion Version, bool AsLibrary)> chosen,
        Dictionary<string, Methodology> byCode,
        List<MethodologyPackageIssueDto> warnings)
    {
        var today = DateOnly.FromDateTime(clock.UtcNow);
        var queue = new Queue<(Methodology Methodology, MethodologyVersion Version)>(chosen.Select(c => (c.Methodology, c.Version)));
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.Count > 0)
        {
            var (owner, version) = queue.Dequeue();
            var onDate = version.EffectiveFrom ?? today;
            foreach (var name in RequestedImports(
                         version.ScriptText ?? string.Empty, version.NumericMode, owner.Kind == MethodologyKind.Library))
            {
                if (chosen.Any(c => string.Equals(c.Methodology.Code, name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var library = byCode.GetValueOrDefault(name);
                var libraryVersion = library?.VersionOn(onDate);
                if (library is null || libraryVersion is null || !IsExportable(libraryVersion))
                {
                    if (reported.Add(name))
                    {
                        warnings.Add(MethodologyPackageIssues.Of(
                            "libraryNotIncluded",
                            $"Library {name} used by {owner.Code} is not in the package: it does not exist, has no version in force or is not a script.",
                            ("library", name),
                            ("usedBy", owner.Code)));
                    }

                    continue;
                }

                if (chosen.Count >= MethodologyPackageLimits.MaxMethodologies)
                {
                    throw MethodologyPackageLimits.Exceeded("methodologies", chosen.Count + 1, MethodologyPackageLimits.MaxMethodologies);
                }

                chosen.Add((library, libraryVersion, true));
                queue.Enqueue((library, libraryVersion));
            }
        }
    }

    private async Task<MethodologyScriptPackageItemDto> MapAsync(
        Methodology methodology,
        MethodologyVersion version,
        bool asLibrary,
        List<MethodologyPackageIssueDto> warnings,
        CancellationToken ct)
    {
        var text = version.ScriptText!;
        var tests = new List<MethodologyScriptPackageTestDto>();
        foreach (var test in (await drafts.GetTestCaseEntitiesAsync(version.Id, ct).ConfigureAwait(false))
                     .OrderBy(t => t.Code, StringComparer.OrdinalIgnoreCase))
        {
            if (TryParse(test.InputJson, out var input) && TryParse(test.ExpectedJson, out var expected))
            {
                tests.Add(new MethodologyScriptPackageTestDto(test.Code, input, expected, test.Tolerance));
            }
            else
            {
                warnings.Add(MethodologyPackageIssues.Of(
                    "testSkipped",
                    $"Test {test.Code} of {methodology.Code} {version.Version} is not valid JSON and was not exported.",
                    ("methodology", methodology.Code),
                    ("test", test.Code)));
            }
        }

        // ✎ integ-ms-builders-script-2: склад речовин - за кодами (довідник, запис), не за Id: інша база розв'язує ними код
        // речовини, який є в кількох довідниках, так само, як джерело.
        var substances = new List<MethodologyScriptPackageSubstanceDto>();
        var registryCodes = new Dictionary<int, string?>();
        foreach (var row in (await drafts.ListSubstanceRowsAsync(version.Id, ct).ConfigureAwait(false)).OrderBy(r => r.Ordinal))
        {
            if (!registryCodes.TryGetValue(row.RegistryDefId, out var registryCode))
            {
                registryCode = (await registries.FindDefinitionByIdAsync(row.RegistryDefId, ct).ConfigureAwait(false))?.Code;
                registryCodes[row.RegistryDefId] = registryCode;
            }

            substances.Add(new MethodologyScriptPackageSubstanceDto(registryCode, row.Code));
        }

        var rules = await drafts.GetAllRulesAsync(version.Id, ct).ConfigureAwait(false);
        var requiredInputs = await drafts.GetAllRequiredInputsAsync(version.Id, ct).ConfigureAwait(false);

        return new MethodologyScriptPackageItemDto(
            methodology.Code,
            new SortedDictionary<string, string>(
                methodology.NameL10n.Values.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal),
            methodology.Kind.ToString(),
            methodology.Group,
            methodology.RowActivityFilter,
            asLibrary,
            new MethodologyScriptPackageVersionDto(
                version.Version,
                version.Status.ToString(),
                version.Level.ToString(),
                version.NumericMode.ToString(),
                version.CalendarMode.ToString(),
                version.TraceLevel.ToString(),
                text,
                Convert.ToHexStringLower(ScriptCompiler.Hash(text)),
                RequestedImports(text, version.NumericMode, methodology.Kind == MethodologyKind.Library),
                tests,
                new MethodologyScriptPackageNotTransferredDto(rules.Count(r => r.IsActive), requiredInputs.Count))
            {
                Substances = substances.Count == 0 ? null : substances,
            });
    }

    private static bool TryParse(string json, out JsonElement element)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }

    private static BusinessRuleException Invalid(string key, string message, params (string Name, string Value)[] details)
    {
        var data = new Dictionary<string, object?> { ["messageKey"] = key };
        foreach (var (name, value) in details)
        {
            data[name] = value;
        }

        return new BusinessRuleException("ECR-CALC-0422", message, data);
    }

    private static string? ProductVersion { get; } = PublicApi.GetPublicBootstrapHandler.MarketingVersion(
        typeof(ExportMethodologyPackageHandler).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }
}

/// <summary>Межі й назва формату пакета методологій v2.</summary>
public static class MethodologyPackageLimits
{
    /// <summary>Назва формату (та сама, що у v1; різняться версією).</summary>
    public const string FormatName = "ecr-methodology-package";

    /// <summary>Версія формату скриптового пакета.</summary>
    public const int FormatVersion = 2;

    /// <summary>Найбільше методологій в одному пакеті.</summary>
    public const int MaxMethodologies = 200;

    /// <summary>Найбільше тестів золотого набору в одній версії.</summary>
    public const int MaxTests = 2000;

    /// <summary>Відмова «перевищено межу».</summary>
    /// <param name="limit">Назва межі.</param>
    /// <param name="actual">Скільки є.</param>
    /// <param name="max">Скільки можна.</param>
    public static BusinessRuleException Exceeded(string limit, int actual, int max)
        => new(
            "ECR-CALC-0422",
            string.Create(CultureInfo.InvariantCulture, $"The package exceeds the limit \"{limit}\": {actual} where the maximum is {max}."),
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.methodologyPackageLimit",
                ["limit"] = limit,
                ["actual"] = actual.ToString(CultureInfo.InvariantCulture),
                ["max"] = max.ToString(CultureInfo.InvariantCulture),
            });
}

/// <summary>Фабрика рядків звіту пакета методологій.</summary>
public static class MethodologyPackageIssues
{
    /// <summary>Рядок звіту з кодом, запасним текстом і параметрами.</summary>
    /// <param name="code">Стабільний код.</param>
    /// <param name="detail">Запасний текст англійською.</param>
    /// <param name="parameters">Параметри тексту каталогу.</param>
    public static MethodologyPackageIssueDto Of(string code, string detail, params (string Name, string Value)[] parameters)
        => new(
            code,
            new SortedDictionary<string, string>(parameters.ToDictionary(p => p.Name, p => p.Value), StringComparer.Ordinal),
            detail);
}
