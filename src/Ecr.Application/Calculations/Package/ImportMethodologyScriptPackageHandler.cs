// src/Ecr.Application/Calculations/Package/ImportMethodologyScriptPackageHandler.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Package;

/// <summary>
/// <c>POST /api/v1/methodologies/package/import</c>: імпорт пакета <c>ecr-methodology-package</c> v2 - план
/// (<c>dryRun=true</c>) або запис вибраних методологій чернетками. Право <c>Calculation.EditFormula</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Імпорт нічого не змінює й не видаляє: він лише СТВОРЮЄ методологію, якої немає, і версію-ЧЕРНЕТКУ. Наявні версії,
/// назва, група, фільтр активності рядків, правила й прив'язки лишаються як були. Публікація - окрема дія іншої людини
/// (чотири ока, золотий набір), імпорт її не обходить.
/// </para>
/// <para>
/// ⛔ Запис приймає лише <c>planHash</c> останньої перевірки: якщо база чи пакет змінилися після плану - <c>409</c> з новим
/// звітом, нічого не записано. Вибрана методологія з блокером - <c>422</c>, нічого не записано. Запис - одна транзакція.
/// </para>
/// <para>
/// ⚠ Зайнятий номер версії замінюється наступним вільним (видно у звіті); версія з тим самим скриптом, режимами й
/// тестами вже є - <c>unchanged</c>, повтор пакета нічого не дублює.
/// </para>
/// <para>
/// ⚠ Діагностики скрипта в ЦІЙ інсталяції (немає таблиці, одиниці, бібліотека не опублікована) - попередження, а не
/// блокер: чернетка з помилками нічого не рахує і не публікується, а автор бачить їх у редакторі.
/// </para>
/// </remarks>
public sealed class ImportMethodologyScriptPackageHandler(
    IMethodologyDraftStore drafts,
    IRegistryStore registries,
    ScriptAnalyzer analyzer,
    ScriptMaterializer materializer,
    IUnitOfWork uow,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право (`02-contracts.md` §9): як на заведення методології, версії й правку скрипта.</summary>
    public const string Permission = "Calculation.EditFormula";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string ImportedEventType = "MethodologyPackageImported";

    /// <summary>Дія: нова методологія з чернеткою.</summary>
    public const string CreateMethodology = "createMethodology";

    /// <summary>Дія: нова чернетка в наявній методології.</summary>
    public const string AddVersion = "addVersion";

    /// <summary>Дія: така сама версія вже є.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>Дія: імпортувати не можна.</summary>
    public const string Blocked = "blocked";

    private sealed record Parsed(
        MethodologyKind Kind,
        CalculationLevel Level,
        NumericMode NumericMode,
        CalendarMode CalendarMode,
        TraceLevel TraceLevel,
        string Text,
        byte[] Hash,
        IReadOnlyList<(string Code, string InputJson, string ExpectedJson, decimal Tolerance)> Tests);

    private sealed class Item
    {
        public required string Code { get; init; }

        public required MethodologyScriptPackageItemDto Source { get; init; }

        public Parsed? Parsed { get; set; }

        public Methodology? Existing { get; set; }

        public string Action { get; set; } = Blocked;

        public string? Version { get; set; }

        public string? RequestedVersion { get; set; }

        public int? MethodologyId { get; set; }

        public int? VersionId { get; set; }

        public List<MethodologyPackageIssueDto> Blockers { get; } = [];

        public List<MethodologyPackageIssueDto> Warnings { get; } = [];

        /// <summary>Склад речовин версії: записи довідників ЦІЄЇ бази, у порядку пакета.</summary>
        public List<long> SubstanceEntryIds { get; } = [];

        public bool Importable => Action is CreateMethodology or AddVersion;
    }

    /// <summary>Будує план і, якщо це не перевірка, записує вибране.</summary>
    /// <param name="request">Пакет, вибір і хеш плану.</param>
    /// <param name="dryRun"><c>true</c> - нічого не писати, лише звіт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-CALC-0422</c>: не той формат, межі, вибрано заблоковане або невідоме; <c>ECR-CALC-0409</c>: план застарів.
    /// </exception>
    public async Task<MethodologyPackageImportReportDto> HandleAsync(
        MethodologyPackageImportRequest request, bool dryRun, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не імпортує методологій.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var package = RequireFormat(request.Package);
        var packageSha = Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(package, ExportMethodologyPackageHandler.SerializerOptions)));

        var items = await PlanAsync(package, userId, ct).ConfigureAwait(false);
        var planHash = PlanHash(packageSha, items);
        var selected = Selection(request.Select, items);

        if (dryRun)
        {
            return Report(items, selected, dryRun: true, applied: false, planHash, packageSha);
        }

        if (!string.Equals(request.PlanHash, planHash, StringComparison.Ordinal))
        {
            throw new BusinessRuleException(
                "ECR-CALC-0409",
                "План імпорту застарів: дані змінилися після перевірки. Нічого не записано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.methodologyPackagePlanStale",
                    ["report"] = Report(items, selected, dryRun: false, applied: false, planHash, packageSha),
                });
        }

        var blocked = items.Where(i => selected.Contains(i.Code) && i.Action == Blocked).Select(i => i.Code).ToList();
        if (blocked.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Імпорт відхилено: вибрано методології з блокерами ({string.Join(", ", blocked)}). Нічого не записано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.methodologyPackageBlocked",
                    ["codes"] = string.Join(", ", blocked),
                    ["report"] = Report(items, selected, dryRun: false, applied: false, planHash, packageSha),
                });
        }

        var toWrite = items.Where(i => i.Importable && selected.Contains(i.Code)).ToList();
        if (toWrite.Count == 0)
        {
            return Report(items, selected, dryRun: false, applied: false, planHash, packageSha);
        }

        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
                foreach (var item in toWrite)
                {
                    await WriteAsync(item, userId, innerCt).ConfigureAwait(false);
                }

                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        clock.UtcNow,
                        ImportedEventType,
                        TargetUserId: null,
                        TargetRoleId: null,
                        JsonSerializer.Serialize(new
                        {
                            packageSha256 = packageSha,
                            planHash,
                            created = toWrite.Select(i => new
                            {
                                code = i.Code,
                                action = i.Action,
                                version = i.Version,
                                methodologyId = i.MethodologyId,
                                versionId = i.VersionId,
                            }),
                        }),
                        userId,
                        currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        return Report(items, selected, dryRun: false, applied: true, planHash, packageSha);
    }

    // ── Формат і межі ──────────────────────────────────────────────────────────

    private static MethodologyScriptPackageDto RequireFormat(MethodologyScriptPackageDto? package)
    {
        if (package is null || !string.Equals(package.Format, MethodologyPackageLimits.FormatName, StringComparison.Ordinal))
        {
            throw FormatRefusal("err.ECR-CALC-0422.methodologyPackageFormat", "The file is not an ecr-methodology-package methodology package.", package?.Version);
        }

        if (package.Version < MethodologyPackageLimits.FormatVersion)
        {
            throw FormatRefusal(
                "err.ECR-CALC-0422.methodologyPackageLegacy",
                "Це пакет перенесення формул зі старої системи (версія 1): цей імпорт приймає лише пакети скриптових методологій версії 2.",
                package.Version);
        }

        if (package.Version > MethodologyPackageLimits.FormatVersion)
        {
            throw FormatRefusal(
                "err.ECR-CALC-0422.methodologyPackageNewer",
                "Пакет створено новішою версією продукту: оновіть цю інсталяцію або вивантажте пакет зі старішої.",
                package.Version);
        }

        var count = package.Methodologies?.Count ?? 0;
        if (count == 0)
        {
            throw FormatRefusal("err.ECR-CALC-0422.methodologyPackageEmpty", "The package contains no methodology.", package.Version);
        }

        if (count > MethodologyPackageLimits.MaxMethodologies)
        {
            throw MethodologyPackageLimits.Exceeded("methodologies", count, MethodologyPackageLimits.MaxMethodologies);
        }

        return package;
    }

    private static BusinessRuleException FormatRefusal(string key, string message, int? version)
        => new(
            "ECR-CALC-0422",
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = key,
                ["version"] = (version ?? 0).ToString(CultureInfo.InvariantCulture),
            });

    // ── План ───────────────────────────────────────────────────────────────────

    private async Task<List<Item>> PlanAsync(MethodologyScriptPackageDto package, int userId, CancellationToken ct)
    {
        var items = new List<Item>();
        foreach (var source in package.Methodologies!)
        {
            var item = new Item { Code = source?.Code?.Trim() ?? string.Empty, Source = source ?? EmptyItem };
            item.Parsed = Validate(item);
            items.Add(item);
        }

        foreach (var group in items.GroupBy(i => i.Code, StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0 && g.Count() > 1))
        {
            foreach (var item in group)
            {
                item.Blockers.Add(MethodologyPackageIssues.Of(
                    "duplicateMethodology", $"Methodology {item.Code} occurs more than once in the package.", ("code", item.Code)));
            }
        }

        // Бібліотеки першими: так їх чернетки вже є, коли пишуться залежні методології, і так показує звіт.
        items = [.. items.OrderBy(i => i.Parsed?.Kind == MethodologyKind.Library ? 0 : 1)];

        var today = DateOnly.FromDateTime(clock.UtcNow);
        var inPackage = new HashSet<string>(items.Select(i => i.Code), StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item.Parsed is not { } parsed || item.Blockers.Count > 0)
            {
                item.Action = Blocked;
                continue;
            }

            await ResolveSubstancesAsync(item, ct).ConfigureAwait(false);
            if (item.Blockers.Count > 0)
            {
                item.Action = Blocked;
                continue;
            }

            item.Existing = await drafts.FindByCodeAsync(item.Code, ct).ConfigureAwait(false);
            await DecideAsync(item, parsed, ct).ConfigureAwait(false);
            if (!item.Importable)
            {
                continue;
            }

            SourceWarnings(item);
            await LibraryWarningsAsync(item, today, inPackage, ct).ConfigureAwait(false);
            await DiagnosticWarningsAsync(item, parsed, userId, ct).ConfigureAwait(false);
        }

        return items;
    }

    /// <summary>
    /// Склад речовин пакета → записи довідників цієї бази за (довідник, код запису). ✎ integ-ms-builders-script-2: той самий
    /// код речовини буває в кількох довідниках (E333 у LAND_AIR_SUBSTANCE, C333 у LAND_HSE400_SUBSTANCE, рядки
    /// LAND_SUBSTANCE_APPLICABILITY), і без складу версії свіжа база дає <c>ambiguousSubstance</c>. Відсутній запис - блокер
    /// плану (нічого не записано), а не чернетка, що не публікується.
    /// </summary>
    private async Task ResolveSubstancesAsync(Item item, CancellationToken ct)
    {
        var substances = item.Source.Content?.Substances ?? [];
        if (substances.Count > SaveMethodologySubstancesHandler.MaxSubstances)
        {
            item.Blockers.Add(MethodologyPackageIssues.Of(
                "tooManySubstances",
                $"The version has {substances.Count} substances where the maximum is {SaveMethodologySubstancesHandler.MaxSubstances}.",
                ("max", SaveMethodologySubstancesHandler.MaxSubstances.ToString(CultureInfo.InvariantCulture))));
            return;
        }

        var definitions = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var substance in substances)
        {
            var registry = substance?.Registry?.Trim() ?? string.Empty;
            var entry = substance?.Entry?.Trim() ?? string.Empty;
            if (!definitions.TryGetValue(registry, out var definitionId))
            {
                definitionId = registry.Length == 0 ? null : (await registries.FindDefinitionAsync(registry, ct).ConfigureAwait(false))?.Id;
                definitions[registry] = definitionId;
            }

            var found = definitionId is { } id && entry.Length > 0
                ? await registries.FindEntryByCodeAsync(id, entry, ct).ConfigureAwait(false)
                : null;
            if (found is null || found.IsDeleted)
            {
                item.Blockers.Add(MethodologyPackageIssues.Of(
                    "substanceMissing",
                    $"Substance entry \"{entry}\" of registry \"{registry}\" is not in this system: load the registry first.",
                    ("registry", registry),
                    ("entry", entry)));
                continue;
            }

            if (!item.SubstanceEntryIds.Contains(found.Id))
            {
                item.SubstanceEntryIds.Add(found.Id);
            }
        }
    }

    private static readonly MethodologyScriptPackageItemDto EmptyItem = new(null, null, null, null, null, false, null);

    /// <summary>Перевірки, яким база не потрібна: коди, переліки, текст, хеш, тести.</summary>
    private static Parsed? Validate(Item item)
    {
        var source = item.Source;
        var blockers = item.Blockers;

        if (!EcrCode.TryCreate(item.Code, out _))
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "invalidCode",
                $"Methodology code \"{item.Code}\" is not valid: Latin letters, digits and underscore, starting with a letter, up to 64.",
                ("code", item.Code)));
        }

        if (source.Content is not { } content)
        {
            blockers.Add(MethodologyPackageIssues.Of("contentMissing", "The methodology has no version in the package."));
            return null;
        }

        var kind = ParseEnum(source.Kind, MethodologyKind.DataDriven, "kind", blockers);
        var level = ParseEnum(content.Level, CalculationLevel.Configuration, "level", blockers);
        var numericMode = ParseEnum(content.NumericMode, NumericMode.Legacy, "numericMode", blockers);
        var calendarMode = ParseEnum(content.CalendarMode, CalendarMode.Actual, "calendarMode", blockers);
        var traceLevel = ParseEnum(content.TraceLevel, TraceLevel.ErrorsOnly, "traceLevel", blockers);

        var version = content.Version?.Trim() ?? string.Empty;
        if (version.Length == 0 || version.Length > CreateMethodologyVersionHandler.MaxVersionLength)
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "invalidVersion",
                $"Version number \"{version}\" must be 1 to {CreateMethodologyVersionHandler.MaxVersionLength} characters.",
                ("version", version),
                ("maxLength", CreateMethodologyVersionHandler.MaxVersionLength.ToString(CultureInfo.InvariantCulture))));
        }

        if ((source.Name ?? new Dictionary<string, string>()).Values.Any(n => (n?.Trim().Length ?? 0) > Methodology.MaxNameLength))
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "nameTooLong",
                $"The methodology name is longer than {Methodology.MaxNameLength} characters.",
                ("maxLength", Methodology.MaxNameLength.ToString(CultureInfo.InvariantCulture))));
        }

        // ✎ AZ-8: назву й групу бачить погоджувач — невидимі символи (U+202E, нульова ширина) підмінили б їх вигляд.
        if ((source.Name ?? new Dictionary<string, string>()).Values.Any(n => Ecr.Domain.Services.DisplayTextRules.HasHiddenCharacters(n?.Trim())))
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "nameInvalidCharacters",
                "The methodology name contains invisible characters (control, text direction or zero-width)."));
        }

        if (Ecr.Domain.Services.DisplayTextRules.HasHiddenCharacters(source.Group?.Trim()))
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "groupInvalidCharacters",
                "The group contains invisible characters (control, text direction or zero-width)."));
        }

        if ((source.Group?.Trim().Length ?? 0) > MaxGroupLength)
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "groupTooLong",
                $"The group is longer than {MaxGroupLength} characters.",
                ("maxLength", MaxGroupLength.ToString(CultureInfo.InvariantCulture))));
        }

        var text = content.ScriptText ?? string.Empty;
        var hash = ScriptCompiler.Hash(text);
        if (string.IsNullOrWhiteSpace(text))
        {
            blockers.Add(MethodologyPackageIssues.Of("scriptEmpty", "The version has no script text."));
        }
        else if (text.Length > ScriptAnalyzer.MaxTextLength)
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "scriptTooLarge",
                $"The script is longer than {ScriptAnalyzer.MaxTextLength} characters.",
                ("limit", ScriptAnalyzer.MaxTextLength.ToString(CultureInfo.InvariantCulture))));
        }
        else if (!string.Equals(content.ScriptHash?.Trim(), Convert.ToHexStringLower(hash), StringComparison.OrdinalIgnoreCase))
        {
            // ⛔ Пакет - артефакт машини: текст, що не збігається зі своїм хешем, пошкоджено або правлено руками.
            blockers.Add(MethodologyPackageIssues.Of(
                "scriptHashMismatch",
                "The script text does not match its checksum: the file is damaged or was edited by hand. Export it again."));
        }

        var tests = ValidateTests(content.Tests ?? [], blockers);

        return new Parsed(kind, level, numericMode, calendarMode, traceLevel, text, hash, tests);
    }

    /// <summary>Найбільша довжина групи (колонка <c>calc.Methodology.Group</c>).</summary>
    public const int MaxGroupLength = 64;

    private static List<(string Code, string InputJson, string ExpectedJson, decimal Tolerance)> ValidateTests(
        IReadOnlyList<MethodologyScriptPackageTestDto> tests, List<MethodologyPackageIssueDto> blockers)
    {
        var result = new List<(string, string, string, decimal)>();
        if (tests.Count > MethodologyPackageLimits.MaxTests)
        {
            blockers.Add(MethodologyPackageIssues.Of(
                "tooManyTests",
                $"The version has {tests.Count} tests where the maximum is {MethodologyPackageLimits.MaxTests}.",
                ("actual", tests.Count.ToString(CultureInfo.InvariantCulture)),
                ("max", MethodologyPackageLimits.MaxTests.ToString(CultureInfo.InvariantCulture))));
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var test in tests)
        {
            var code = test?.Code?.Trim() ?? string.Empty;
            if (test is null || !EcrCode.TryCreate(code, out _) || !seen.Add(code) || test.Tolerance < 0
                || test.Input.ValueKind == JsonValueKind.Undefined || test.Expected.ValueKind == JsonValueKind.Undefined)
            {
                blockers.Add(TestInvalid(code));
                continue;
            }

            var input = JsonSerializer.Serialize(test.Input);
            var expected = JsonSerializer.Serialize(test.Expected);
            try
            {
                TestCaseJson.RequireInput(code, input);
                TestCaseJson.RequireExpected(code, expected);
            }
            catch (Exception ex) when (ex is BusinessRuleException or DomainException)
            {
                blockers.Add(TestInvalid(code));
                continue;
            }

            result.Add((code, input, expected, test.Tolerance));
        }

        return result;
    }

    private static MethodologyPackageIssueDto TestInvalid(string code)
        => MethodologyPackageIssues.Of(
            "testInvalid",
            $"Test \"{code}\" is not valid: code, duplicate, negative tolerance or the shape of its input or expected values.",
            ("test", code));

    /// <summary>Перелік із рядка пакета: лише ІМ'Я (число замість імені - помилка), порожнє - типове значення.</summary>
    private static TEnum ParseEnum<TEnum>(string? text, TEnum fallback, string field, List<MethodologyPackageIssueDto> blockers)
        where TEnum : struct, Enum
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return fallback;
        }

        if (char.IsLetter(trimmed[0]) && Enum.TryParse<TEnum>(trimmed, ignoreCase: true, out var value) && Enum.IsDefined(value))
        {
            return value;
        }

        blockers.Add(MethodologyPackageIssues.Of(
            "invalidValue",
            $"Field {field} has an unknown value \"{trimmed}\".",
            ("field", field),
            ("value", trimmed)));
        return fallback;
    }

    /// <summary>Нова методологія, нова чернетка чи вже є така сама версія.</summary>
    private async Task DecideAsync(Item item, Parsed parsed, CancellationToken ct)
    {
        var requested = item.Source.Content!.Version!.Trim();
        item.Version = requested;

        if (item.Existing is not { } existing)
        {
            item.Action = CreateMethodology;
            return;
        }

        item.MethodologyId = existing.Id;

        if (existing.Kind != parsed.Kind)
        {
            item.Blockers.Add(MethodologyPackageIssues.Of(
                "kindDiffers",
                $"Methodology {existing.Code} already exists with kind {existing.Kind}, the package has {parsed.Kind}.",
                ("existing", existing.Kind.ToString()),
                ("package", parsed.Kind.ToString())));
            item.Action = Blocked;
            return;
        }

        foreach (var version in existing.Versions
                     .Where(v => v.Engine == MethodologyEngine.Script
                                 && v.ScriptText is not null
                                 && v.Level == parsed.Level
                                 && v.NumericMode == parsed.NumericMode
                                 && v.CalendarMode == parsed.CalendarMode
                                 && v.TraceLevel == parsed.TraceLevel
                                 && ScriptCompiler.Hash(v.ScriptText).AsSpan().SequenceEqual(parsed.Hash))
                     .OrderByDescending(v => v.Id))
        {
            if (await SameTestsAsync(version.Id, parsed, ct).ConfigureAwait(false))
            {
                item.Action = Unchanged;
                item.Version = version.Version;
                item.VersionId = version.Id;
                return;
            }
        }

        var taken = existing.Versions.Select(v => v.Version).ToList();
        if (taken.Contains(requested, StringComparer.Ordinal))
        {
            var free = TemplateImportPlanner.NextFreeVersion(requested, taken);
            if (free.Length > CreateMethodologyVersionHandler.MaxVersionLength)
            {
                item.Blockers.Add(MethodologyPackageIssues.Of(
                    "versionNumberUnavailable",
                    $"Version {requested} is taken and no free number fits {CreateMethodologyVersionHandler.MaxVersionLength} characters.",
                    ("version", requested)));
                item.Action = Blocked;
                return;
            }

            item.RequestedVersion = requested;
            item.Version = free;
            item.Warnings.Add(MethodologyPackageIssues.Of(
                "versionRenumbered",
                $"Version {requested} already exists with other content: the draft will be created as {free}.",
                ("requested", requested),
                ("version", free)));
        }

        if (!existing.IsActive)
        {
            item.Warnings.Add(MethodologyPackageIssues.Of("methodologyInactive", "The methodology exists but is switched off."));
        }

        item.Action = AddVersion;
    }

    private async Task<bool> SameTestsAsync(int versionId, Parsed parsed, CancellationToken ct)
    {
        var stored = (await drafts.GetTestCaseEntitiesAsync(versionId, ct).ConfigureAwait(false))
            .Select(t => TestKey(t.Code, Minify(t.InputJson), Minify(t.ExpectedJson), t.Tolerance))
            .Order(StringComparer.Ordinal)
            .ToList();
        var incoming = parsed.Tests
            .Select(t => TestKey(t.Code, t.InputJson, t.ExpectedJson, t.Tolerance))
            .Order(StringComparer.Ordinal)
            .ToList();
        return stored.SequenceEqual(incoming, StringComparer.Ordinal);
    }

    private static string TestKey(string code, string input, string expected, decimal tolerance)
        => string.Join('\u001f', code.ToUpperInvariant(), input, expected, tolerance.ToString("G29", CultureInfo.InvariantCulture));

    private static string Minify(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static void SourceWarnings(Item item)
    {
        var content = item.Source.Content!;
        if (!string.IsNullOrWhiteSpace(content.Status)
            && !string.Equals(content.Status.Trim(), nameof(TemplateVersionStatus.Published), StringComparison.OrdinalIgnoreCase))
        {
            item.Warnings.Add(MethodologyPackageIssues.Of(
                "sourceNotPublished",
                $"In the source system this version was not published (status {content.Status}).",
                ("status", content.Status.Trim())));
        }

        if (content.NotTransferred is { Rules: > 0 } rules)
        {
            item.Warnings.Add(MethodologyPackageIssues.Of(
                "rulesNotTransferred",
                $"The source version had {rules.Rules} applicability rules: the package does not carry them.",
                ("count", rules.Rules.ToString(CultureInfo.InvariantCulture))));
        }

        if (content.NotTransferred is { RequiredInputs: > 0 } inputs)
        {
            item.Warnings.Add(MethodologyPackageIssues.Of(
                "requiredInputsNotTransferred",
                $"The source version had {inputs.RequiredInputs} required input columns: the package does not carry them.",
                ("count", inputs.RequiredInputs.ToString(CultureInfo.InvariantCulture))));
        }

        var filter = string.IsNullOrWhiteSpace(item.Source.RowActivityFilter) ? null : item.Source.RowActivityFilter.Trim();
        if (filter is not null && !string.Equals(filter, item.Existing?.RowActivityFilter, StringComparison.Ordinal))
        {
            item.Warnings.Add(MethodologyPackageIssues.Of(
                "rowActivityFilterNotTransferred",
                $"The source methodology has a row activity filter ({filter}): import does not set it.",
                ("filter", filter)));
        }
    }

    private async Task LibraryWarningsAsync(Item item, DateOnly today, HashSet<string> inPackage, CancellationToken ct)
    {
        foreach (var name in (item.Source.Content!.Imports ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var library = EcrCode.TryCreate(name, out _) ? await drafts.FindByCodeAsync(name, ct).ConfigureAwait(false) : null;
            if (library?.VersionOn(today) is { Engine: MethodologyEngine.Script })
            {
                continue;
            }

            item.Warnings.Add(inPackage.Contains(name)
                ? MethodologyPackageIssues.Of(
                    "libraryInPackage",
                    $"The script imports library {name}, which is in this package: publish the library first, then re-save this script.",
                    ("library", name))
                : MethodologyPackageIssues.Of(
                    "libraryMissing",
                    $"The script imports library {name}, which has no published script version here and is not in the package.",
                    ("library", name)));
        }
    }

    private async Task DiagnosticWarningsAsync(Item item, Parsed parsed, int userId, CancellationToken ct)
    {
        var methodology = item.Existing ?? NewMethodology(item, parsed);
        var probe = NewDraft(methodology.Id, item.Version!, parsed, userId);
        var analysis = await analyzer.AnalyzeAsync(parsed.Text, methodology, probe, ct).ConfigureAwait(false);
        if (analysis.Diagnostics.Count == 0)
        {
            return;
        }

        var first = analysis.Diagnostics[0];
        item.Warnings.Add(MethodologyPackageIssues.Of(
            "scriptDiagnostics",
            $"The script has {analysis.Diagnostics.Count} problem(s) in this system; the first is at line {first.Line}: {first.Message}",
            ("count", analysis.Diagnostics.Count.ToString(CultureInfo.InvariantCulture)),
            ("line", first.Line.ToString(CultureInfo.InvariantCulture)),
            ("first", first.Message)));
    }

    private static Methodology NewMethodology(Item item, Parsed parsed)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var source = item.Source.Name ?? new Dictionary<string, string>();
        var fallback = source.FirstOrDefault(kv => string.Equals(kv.Key, "en", StringComparison.OrdinalIgnoreCase)).Value?.Trim();
        fallback = string.IsNullOrEmpty(fallback) ? item.Code : fallback;

        foreach (var language in Methodology.NameLanguages)
        {
            var own = source.FirstOrDefault(kv => string.Equals(kv.Key, language, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
            names[language] = string.IsNullOrEmpty(own) ? fallback : own;
        }

        var methodology = new Methodology(EcrCode.Create(item.Code), new LocalizedText(names));
        methodology.SetKind(parsed.Kind);
        methodology.SetGroup(string.IsNullOrWhiteSpace(item.Source.Group) ? null : item.Source.Group.Trim());
        return methodology;
    }

    private MethodologyVersion NewDraft(int methodologyId, string version, Parsed parsed, int userId)
    {
        var draft = new MethodologyVersion(methodologyId, version, parsed.Level, userId, clock.UtcNow, MethodologyEngine.Script);
        draft.SetModes(parsed.NumericMode, parsed.CalendarMode, parsed.TraceLevel);
        draft.SetScript(parsed.Text, parsed.Hash);
        return draft;
    }

    // ── Вибір, хеш плану, звіт ─────────────────────────────────────────────────

    private static HashSet<string> Selection(IReadOnlyList<string>? select, List<Item> items)
    {
        if (select is null)
        {
            return new HashSet<string>(items.Where(i => i.Importable).Select(i => i.Code), StringComparer.OrdinalIgnoreCase);
        }

        var known = new HashSet<string>(items.Select(i => i.Code), StringComparer.OrdinalIgnoreCase);
        var unknown = select.Where(s => !known.Contains(s?.Trim() ?? string.Empty)).ToList();
        if (unknown.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"У виборі є методології, яких немає в пакеті: {string.Join(", ", unknown)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.methodologyPackageSelectUnknown",
                    ["codes"] = string.Join(", ", unknown),
                });
        }

        return new HashSet<string>(select.Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Хеш плану: вміст пакета + що імпорт зробить із кожною методологією (дія, номер версії, блокери). Від вибору НЕ
    /// залежить - людина знімає позначки вже після перевірки. Попередження теж поза хешем: вони нічого не змінюють у записі.
    /// </summary>
    private static string PlanHash(string packageSha, List<Item> items)
    {
        var state = string.Join(
            '\n',
            items.Select(i => string.Join(
                '\u001f',
                i.Code.ToUpperInvariant(),
                i.Action,
                i.Version ?? string.Empty,
                i.MethodologyId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                i.Action == Unchanged ? i.VersionId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty : string.Empty,
                string.Join(',', i.Blockers.Select(b => b.Code)))));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(packageSha + "|" + state)));
    }

    private static MethodologyPackageImportReportDto Report(
        List<Item> items, HashSet<string> selected, bool dryRun, bool applied, string planHash, string packageSha)
    {
        var chosen = items.Where(i => i.Importable && selected.Contains(i.Code)).ToList();
        var outcome = applied ? "imported"
            : chosen.Count > 0 ? "ready"
            : items.Any(i => i.Action == Blocked) ? "blocked"
            : "unchanged";

        return new MethodologyPackageImportReportDto(
            dryRun,
            applied,
            outcome,
            planHash,
            packageSha,
            [.. items.Select(i => new MethodologyPackageImportItemDto(
                i.Code,
                new SortedDictionary<string, string>(
                    (i.Source.Name ?? new Dictionary<string, string>())
                        .Where(kv => kv.Value is not null)
                        .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key.ToLowerInvariant(), g => g.First().Value),
                    StringComparer.Ordinal),
                i.Source.Kind,
                i.Blockers.Count > 0 ? Blocked : i.Action,
                i.Importable && selected.Contains(i.Code),
                i.Version,
                i.RequestedVersion,
                i.Source.Content?.Status,
                i.Parsed?.Tests.Count ?? 0,
                i.Parsed is null ? 0 : i.Parsed.Text.Split('\n').Length,
                i.MethodologyId,
                i.VersionId,
                i.Blockers,
                i.Warnings))],
            [],
            new MethodologyPackageImportTotalsDto(
                chosen.Count(i => i.Action == CreateMethodology),
                chosen.Count,
                items.Count(i => i.Action == Unchanged),
                items.Count(i => i.Action == Blocked),
                items.Sum(i => i.Warnings.Count)));
    }

    // ── Запис ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Пише одну методологію тими самими входами домену, що й конфігуратор: методологія, чернетка, режими, текст
    /// скрипта (з матеріалізацією, коли текст чистий - як <see cref="SaveMethodologyScriptHandler"/>), тести.
    /// </summary>
    private async Task WriteAsync(Item item, int userId, CancellationToken ct)
    {
        var parsed = item.Parsed!;

        if (item.Action == CreateMethodology)
        {
            var created = NewMethodology(item, parsed);
            drafts.AddMethodology(created);
            await uow.SaveChangesAsync(ct).ConfigureAwait(false);
            item.MethodologyId = created.Id;
        }

        var methodologyId = item.MethodologyId!.Value;
        var aggregate = await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Методологія {methodologyId} зникла під час імпорту.");

        var draft = NewDraft(methodologyId, item.Version!, parsed, userId);

        // Номер версії перевіряє агрегат (`UQ_MethodologyVersion`), як і в конфігураторі.
        aggregate.AddVersion(draft);
        item.VersionId = await drafts.SaveDraftAsync(draft, copyFromVersionId: null, ct).ConfigureAwait(false);

        // Склад речовин - ДО перевірки оточення й матеріалізації: довідник, який уже вживає методологія, розв'язує код
        // речовини однозначно (ScriptSubstanceResolver), а матеріалізація бере речовини, які версія вже має.
        for (var ordinal = 0; ordinal < item.SubstanceEntryIds.Count; ordinal++)
        {
            drafts.Add(draft.AddSubstance(item.SubstanceEntryIds[ordinal], ordinal));
        }

        if (item.SubstanceEntryIds.Count > 0)
        {
            await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var analysis = await analyzer.AnalyzeAsync(parsed.Text, aggregate, draft, ct).ConfigureAwait(false);
        if (analysis.Diagnostics.Count == 0 && analysis.Compilation.Script is { } script && analysis.Environment is { } environment)
        {
            await materializer
                .MaterializeAsync(draft.Id, methodologyId, script, environment, new ScriptMaterializeOptions(Publish: false), ct)
                .ConfigureAwait(false);
        }

        foreach (var (code, input, expected, tolerance) in parsed.Tests)
        {
            drafts.Add(draft.AddTestCase(code, input, expected, tolerance));
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
