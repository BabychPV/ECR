// src/Ecr.Application/Templates/Package/Import/TemplateImportPlanner.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// План імпорту пакета шаблону проти стану бази (DESIGN-TEMPLATE-PACKAGE-2026-12-02 §4, §6a): що станеться з шаблоном,
/// з кожною залежністю, що блокує, що попереджає, вплив на звіти SSRS і хеш плану. Чиста функція: база вже прочитана
/// (<see cref="TemplateImportState"/>), нічого не пише.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Нічого не прийнято наперед (рішення людини 02.12): відсутня чи неповна ОБОВ'ЯЗКОВА залежність без явної згоди в
/// <see cref="TemplateImportAcceptDto"/> — блокер <c>dependencyNotAccepted</c> із переліком, хто її потребує. Половинчастої
/// чернетки з обірваними посиланнями не буває.
/// </para>
/// <para>
/// ⚠ Порівняння залежностей — у ФОРМІ ПАКЕТА: наявні довідники й типи читаються тим самим мапером, що й експорт
/// (<see cref="TemplatePackageMapper.MapDependencies"/>), тож «same» означає «експорт дав би той самий текст».
/// </para>
/// </remarks>
public static class TemplateImportPlanner
{
    /// <summary>Скільки елементів переліку показувати у звіті.</summary>
    public const int ListCap = 50;

    /// <summary>Стеля колонок стабільної в'юхи (<c>rpt.usp_GenerateStableViews</c>).</summary>
    public const int StableViewColumnCeiling = 1000;

    /// <summary>Будує план.</summary>
    /// <param name="package">Пакет (межі вже перевірено <see cref="TemplatePackageLimits"/>).</param>
    /// <param name="state">Стан бази.</param>
    /// <param name="accept">Згоди; <c>null</c> — жодної.</param>
    /// <param name="formulaEngine">Рушій виразів; <c>null</c> — вирази не перевіряються (попередження).</param>
    /// <returns>Звіт із <c>outcome</c> <c>planned</c>, <c>blocked</c> або <c>unchanged</c>.</returns>
    public static TemplateImportReportDto Plan(
        TemplatePackageDto package,
        TemplateImportState state,
        TemplateImportAcceptDto? accept,
        IFormulaEngine? formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(state);

        var blockers = new List<TemplateImportIssueDto>();
        var warnings = new List<TemplateImportIssueDto>();
        var renames = new List<TemplateImportRenameDto>();
        var version = package.TemplateVersion;

        // ── Шаблон і номер версії ───────────────────────────────────────────────
        var mode = state.TemplateExists ? "newVersionOfExisting" : "new";
        var identicalDraft = state.Versions.Any(v =>
            v.Status == TemplateVersionStatus.Draft
            && string.Equals(v.Version, version.Version, StringComparison.Ordinal)
            && v.Content is not null
            && SameJson(v.Content, version));

        var targetVersion = version.Version;
        string? requestedVersion = null;
        if (!identicalDraft && state.Versions.Any(v => string.Equals(v.Version, version.Version, StringComparison.Ordinal)))
        {
            targetVersion = NextFreeVersion(version.Version, state.Versions.Select(v => v.Version));
            requestedVersion = version.Version;
            renames.Add(new TemplateImportRenameDto("version", version.Version, targetVersion));
            warnings.Add(new TemplateImportIssueDto(
                "versionRenamed", package.Template.Code, $"Версія {version.Version} уже є в шаблоні; чернетку буде створено як {targetVersion}."));
        }

        // ── Одиниці й методології: лише посилання ───────────────────────────────
        var units = new HashSet<string>(state.UnitCodes, StringComparer.OrdinalIgnoreCase);
        foreach (var unit in package.Dependencies.Units.Where(u => !units.Contains(u.Code)))
        {
            blockers.Add(new TemplateImportIssueDto("missingUnit", unit.Code, $"Одиниці «{unit.Code}» немає в каталозі."));
        }

        var methodologies = new HashSet<string>(state.MethodologyCodes, StringComparer.Ordinal);
        foreach (var methodology in package.Dependencies.Methodologies.Where(m => !methodologies.Contains(m.Code)))
        {
            blockers.Add(new TemplateImportIssueDto(
                "missingMethodology", methodology.Code, $"Методології «{methodology.Code}» немає: спершу імпортуйте пакет методологій."));
        }

        // ── Залежності ──────────────────────────────────────────────────────────
        var needs = Needs.Of(package);
        var registries = package.Dependencies.Registries
            .Select(r => Registry(r, state.Registries.FirstOrDefault(e => Same(e.Code, r.Code)), needs))
            .ToList();
        var permitTypes = package.Dependencies.PermitTypes
            .Select(p => PermitType(p, state.PermitTypes.FirstOrDefault(e => Same(e.Code, p.Code))))
            .ToList();
        var permitGroups = package.Dependencies.PermitGroups
            .Select(g => PermitGroup(g, state.PermitGroups.FirstOrDefault(e => Same(e.Code, g.Code))))
            .ToList();

        registries = [.. registries.Select(r => EntryFidelity(
            r,
            package.Dependencies.Registries.First(p => Same(p.Code, r.Code)),
            state.Registries.FirstOrDefault(e => Same(e.Code, r.Code)),
            needs,
            warnings))];

        Accept(registries, accept?.CreateRegistries, accept?.ExtendRegistries, "registry", blockers, warnings);
        Accept(permitTypes, accept?.CreatePermitTypes, accept?.ExtendPermitTypes, "permitType", blockers, warnings);

        // ⚠ Групи типів дозволів — під тими самими згодами, що й типи (окремих переліків формат запиту не має).
        Accept(permitGroups, accept?.CreatePermitTypes, accept?.ExtendPermitTypes, "permitGroup", blockers, warnings);

        foreach (var incompatible in registries.Concat(permitTypes).Concat(permitGroups).Where(d => d.Status == "incompatible"))
        {
            blockers.Add(new TemplateImportIssueDto("incompatibleDependency", incompatible.Code, incompatible.Reason ?? string.Empty));
        }

        // ── Структура й вирази ──────────────────────────────────────────────────
        var structureProblems = new List<TemplateImportIssueDto>();
        var graph = TemplatePackageGraph.Build(version, structureProblems);
        blockers.AddRange(structureProblems);
        if (formulaEngine is null)
        {
            warnings.Add(new TemplateImportIssueDto("expressionsNotChecked", package.Template.Code, "Рушій виразів недоступний: вирази перевірить публікація."));
        }
        else
        {
            CheckExpressions(version, graph, formulaEngine, blockers);
        }

        // ── Зв'язки: код унікальний по всій системі — зайнятий отримує суфікс (як у клоні) ──────────────
        var taken = new HashSet<string>(state.TakenRelationCodes, StringComparer.OrdinalIgnoreCase);
        foreach (var relation in version.Relations.Where(r => taken.Contains(r.Code)))
        {
            renames.Add(new TemplateImportRenameDto("relation", relation.Code, relation.Code + "_v<id нової версії>"));
        }

        foreach (var warning in package.Warnings ?? [])
        {
            warnings.Add(new TemplateImportIssueDto("packageWarning", package.Template.Code, warning));
        }

        var ssrs = state.TemplateExists ? SsrsImpact(version, state.Versions) : null;
        if (ssrs is not null)
        {
            foreach (var change in ssrs.TypeFamilyChanges)
            {
                warnings.Add(new TemplateImportIssueDto("publishWillFail", change, "Зміна родини типу колонки: публікацію буде відхилено (D-478)."));
            }
        }

        var tables = version.Sheets.SelectMany(s => s.Tables).ToList();
        var templatePlan = new TemplateImportTemplatePlanDto(
            package.Template.Code,
            mode,
            targetVersion,
            requestedVersion,
            version.Sheets.Count,
            tables.Count,
            tables.Sum(t => t.Columns.Count),
            tables.Sum(t => t.Rows.Count),
            tables.Sum(t => t.Formulas.Count));

        var packageSha = PackageSha256(package);
        var outcome = identicalDraft ? "unchanged" : blockers.Count > 0 ? "blocked" : "planned";

        return new TemplateImportReportDto(
            DryRun: true,
            Applied: false,
            outcome,
            PlanHash(packageSha, state),
            packageSha,
            templatePlan,
            registries,
            permitTypes,
            permitGroups,
            blockers,
            warnings,
            ssrs,
            renames);
    }

    /// <summary>SHA-256 пакета в канонічній серіалізації (відступи й порядок властивостей вхідного JSON не важать).</summary>
    /// <param name="package">Пакет.</param>
    public static string PackageSha256(TemplatePackageDto package)
        => Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(package, ExportTemplatePackageHandler.SerializerOptions)));

    /// <summary>
    /// Хеш плану: пакет + стан бази, від якого план залежить. Інший стан між сухим прогоном і записом (хтось додав запис
    /// у довідник, опублікував версію) — інший хеш, запис відмовляє <c>409</c>.
    /// </summary>
    /// <param name="packageSha256">SHA-256 пакета.</param>
    /// <param name="state">Стан бази.</param>
    public static string PlanHash(string packageSha256, TemplateImportState state)
    {
        var stateJson = JsonSerializer.Serialize(state, ExportTemplatePackageHandler.SerializerOptions);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(packageSha256 + "|" + stateJson)));
    }

    /// <summary>Наступний вільний номер: остання числова частина +1 (<c>1.0.0.0</c> → <c>1.0.0.1</c>).</summary>
    /// <param name="version">Зайнятий номер.</param>
    /// <param name="existing">Наявні номери.</param>
    public static string NextFreeVersion(string version, IEnumerable<string> existing)
    {
        var taken = new HashSet<string>(existing, StringComparer.Ordinal);
        var parts = version.Split('.');
        var last = parts.Length - 1;
        var number = int.TryParse(parts[last], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var prefix = int.TryParse(parts[last], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? string.Join('.', parts[..last])
            : version;

        for (var i = number + 1; i < number + 10_000; i++)
        {
            var candidate = (prefix.Length == 0 ? string.Empty : prefix + ".") + i.ToString(CultureInfo.InvariantCulture);
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return version + "-import";
    }

    // ── Залежності: довідники ───────────────────────────────────────────────────

    /// <summary>Що з довідників справді потрібне шаблону: довідник, записи й рівні — і хто їх потребує.</summary>
    private sealed class Needs
    {
        public Dictionary<string, List<string>> RegistryBy { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<string>> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<string>> Levels { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<string>> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static Needs Of(TemplatePackageDto package)
        {
            var needs = new Needs();
            foreach (var field in package.TemplateVersion.HeaderFields.Where(f => f.LookupRegistry is not null))
            {
                needs.By(field.LookupRegistry!, $"headerField {field.Code}");
            }

            foreach (var sheet in package.TemplateVersion.Sheets)
            {
                foreach (var table in sheet.Tables)
                {
                    var lookups = table.Columns.Where(c => c.LookupRegistry is not null).ToDictionary(c => c.Code, StringComparer.Ordinal);
                    foreach (var column in lookups.Values)
                    {
                        needs.By(column.LookupRegistry!, $"column {sheet.Code}/{table.Code}/{column.Code}");
                        if (!string.IsNullOrWhiteSpace(column.DefaultValue))
                        {
                            needs.Entry(column.LookupRegistry!, column.DefaultValue.Trim());
                        }

                        if (column.LookupFilter is { } filter
                            && filter.StartsWith("level=", StringComparison.Ordinal)
                            && filter.Length > "level=".Length)
                        {
                            Add(needs.Levels, column.LookupRegistry!, filter["level=".Length..]);
                        }
                    }

                    foreach (var row in table.Rows)
                    {
                        foreach (var (columnCode, text) in row.CellDefaults ?? new Dictionary<string, string>())
                        {
                            if (lookups.TryGetValue(columnCode, out var lookup) && !string.IsNullOrWhiteSpace(text))
                            {
                                needs.Entry(lookup.LookupRegistry!, text.Trim());
                            }
                        }
                    }

                    if (table.RowExclusion is { } exclusion)
                    {
                        foreach (var entry in exclusion.CountedEntries)
                        {
                            needs.By(entry.Registry, $"rowExclusion {sheet.Code}/{table.Code}");
                            needs.Entry(entry.Registry, entry.Entry);
                        }
                    }
                }
            }

            foreach (var permit in package.Dependencies.PermitTypes)
            {
                needs.By(permit.HeaderRegistry, $"permitType {permit.Code}");
                foreach (var table in permit.Tables)
                {
                    needs.By(table.Registry, $"permitType {permit.Code}");
                }

                foreach (var field in permit.Fields)
                {
                    Add(needs.Fields, field.Registry, field.Field);
                    if (field.ListRegistry is not null)
                    {
                        needs.By(field.ListRegistry, $"permitType {permit.Code}");
                    }
                }
            }

            foreach (var group in package.Dependencies.PermitGroups)
            {
                needs.By(group.Registry, $"permitGroup {group.Code}");
            }

            // Поля-посилання обов'язкового довідника тягнуть довідник, на який посилаються (до нерухомої точки).
            var byCode = package.Dependencies.Registries.ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var registry in needs.RegistryBy.Keys.ToList())
                {
                    if (!byCode.TryGetValue(registry, out var dto))
                    {
                        continue;
                    }

                    foreach (var field in dto.Fields.Where(f => f.RefRegistry is not null))
                    {
                        if (!needs.RegistryBy.ContainsKey(field.RefRegistry!))
                        {
                            changed = true;
                        }

                        needs.By(field.RefRegistry!, $"registry {registry}.{field.Code}");
                    }
                }
            }

            return needs;
        }

        private void By(string registry, string who)
        {
            if (!RegistryBy.TryGetValue(registry, out var list))
            {
                RegistryBy[registry] = list = [];
            }

            if (!list.Contains(who, StringComparer.Ordinal))
            {
                list.Add(who);
            }
        }

        private void Entry(string registry, string entry) => Add(Entries, registry, entry);

        private static void Add(Dictionary<string, HashSet<string>> map, string registry, string code)
        {
            if (!map.TryGetValue(registry, out var set))
            {
                map[registry] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            set.Add(code);
        }
    }

    private static TemplateImportDependencyDto Registry(
        TemplatePackageRegistryDto package, TemplatePackageRegistryDto? existing, Needs needs)
    {
        var requiredBy = needs.RegistryBy.TryGetValue(package.Code, out var by) ? by : [];
        var requiredEntries = needs.Entries.TryGetValue(package.Code, out var e) ? e : [];
        var requiredLevels = needs.Levels.TryGetValue(package.Code, out var l) ? l : [];
        var requiredFields = needs.Fields.TryGetValue(package.Code, out var f) ? f : [];

        if (existing is null)
        {
            var absent = package.EntriesOmitted is null
                ? requiredEntries.Where(code => !package.Entries.Any(x => x.Code == code)).Order(StringComparer.Ordinal).ToList()
                : [];
            if (absent.Count > 0)
            {
                return new TemplateImportDependencyDto(
                    package.Code, "incompatible", requiredBy.Count > 0, Cap(requiredBy), null, [], [], 0,
                    "потрібних шаблону записів немає в пакеті: " + string.Join(", ", absent));
            }

            var all = package.Fields.Select(x => "field:" + x.Code)
                .Concat(package.Levels.Select(x => "level:" + x.Code))
                .Concat(package.Keys.Select(x => "key:" + x.Code))
                .Concat((package.Rules ?? []).Select(x => "rule:" + x.Code))
                .Concat(package.Entries.Select(x => "entry:" + x.Code))
                .ToList();
            return new TemplateImportDependencyDto(
                package.Code, "missing", requiredBy.Count > 0, Cap(requiredBy), new TemplateImportAdditionsDto(all.Count, Cap(all)),
                Cap(RequiredItems(requiredEntries, requiredLevels, requiredFields)), [], 0, null);
        }

        var incompatible = new List<string>();
        var additions = new List<string>();
        var differences = new List<string>();

        if (package.IsHierarchical && !existing.IsHierarchical && package.Levels.Count > 0)
        {
            incompatible.Add("наявний довідник плоский, а пакет — ієрархічний");
        }

        if (package.IsTemporal != existing.IsTemporal)
        {
            differences.Add($"isTemporal: {existing.IsTemporal} ≠ {package.IsTemporal}");
        }

        if (!SameJson(package.NameL10n, existing.NameL10n))
        {
            differences.Add("nameL10n");
        }

        var existingFields = existing.Fields.ToDictionary(x => x.Code, StringComparer.Ordinal);
        foreach (var field in package.Fields)
        {
            if (!existingFields.TryGetValue(field.Code, out var other))
            {
                additions.Add("field:" + field.Code);
                continue;
            }

            if (field.DataType != other.DataType)
            {
                incompatible.Add($"поле {field.Code}: тип {other.DataType} ≠ {field.DataType}");
            }
            else if (!string.Equals(field.RefRegistry, other.RefRegistry, StringComparison.OrdinalIgnoreCase))
            {
                incompatible.Add($"поле {field.Code}: посилання на {other.RefRegistry ?? "—"} ≠ {field.RefRegistry ?? "—"}");
            }
            else if (!SameJson(field, other))
            {
                differences.Add("field:" + field.Code);
            }
        }

        var existingLevels = existing.Levels.Select(x => x.Code).ToHashSet(StringComparer.Ordinal);
        additions.AddRange(package.Levels.Where(x => !existingLevels.Contains(x.Code)).Select(x => "level:" + x.Code));
        // ⛔ Правила НАЯВНОГО довідника не додаються й не змінюються ніколи (вони змінили б перевірку наявних даних): відсутнє
        // чи інше правило — лише розбіжність наявного.
        if (package.Rules is not null)
        {
            var existingRules = (existing.Rules ?? []).ToDictionary(x => x.Code, StringComparer.Ordinal);
            differences.AddRange(package.Rules
                .Where(r => !existingRules.TryGetValue(r.Code, out var other) || !SameJson(r, other))
                .Select(r => "rule:" + r.Code));
        }

        var existingKeys = existing.Keys.Select(x => x.Code).ToHashSet(StringComparer.Ordinal);
        additions.AddRange(package.Keys.Where(x => !existingKeys.Contains(x.Code)).Select(x => "key:" + x.Code));

        if (package.EntriesOmitted is null && existing.EntriesOmitted is null)
        {
            var existingEntries = existing.Entries.ToDictionary(x => x.Code, StringComparer.Ordinal);
            foreach (var entry in package.Entries)
            {
                if (!existingEntries.TryGetValue(entry.Code, out var other))
                {
                    additions.Add("entry:" + entry.Code);
                }
                else if (!SameJson(entry, other))
                {
                    differences.Add("entry:" + entry.Code);
                }
            }
        }

        var missingRequired = RequiredItems(requiredEntries, requiredLevels, requiredFields)
            .Where(item => additions.Contains(item, StringComparer.Ordinal))
            .ToList();

        // ⛔ Потрібний шаблону запис, якого немає НІ в пакеті, НІ в базі (видалений у джерелі), не з'явиться ні з якою згодою.
        if (package.EntriesOmitted is null)
        {
            var unavailable = requiredEntries
                .Where(code => !package.Entries.Any(x => x.Code == code) && !existing.Entries.Any(x => x.Code == code))
                .Order(StringComparer.Ordinal)
                .ToList();
            if (unavailable.Count > 0)
            {
                incompatible.Add("потрібних шаблону записів немає ні в пакеті, ні в базі: " + string.Join(", ", unavailable));
            }
        }

        var status = incompatible.Count > 0 ? "incompatible" : additions.Count + differences.Count > 0 ? "differs" : "same";
        return new TemplateImportDependencyDto(
            package.Code,
            status,
            requiredBy.Count > 0,
            Cap(requiredBy),
            additions.Count > 0 ? new TemplateImportAdditionsDto(additions.Count, Cap(additions)) : null,
            Cap(missingRequired),
            Cap(differences),
            differences.Count,
            incompatible.Count > 0 ? string.Join("; ", incompatible) : null);
    }

    /// <summary>
    /// ⛔ Те, що ручний шлях запису (<c>UpsertRegistryEntryHandler</c>) перенести НЕ може, — видно в плані, а не губиться мовчки:
    /// неактивний запис не стає активним (пропускається, попередження <c>inactiveEntriesSkipped</c>; потрібний шаблону —
    /// несумісність); порядок нових записів ручний шлях не задає (попередження <c>entryOrderNotPreserved</c>); одиниця значення,
    /// відмінна від одиниці поля, не записується — несумісність <c>entryValueUnitUnsupported</c>.
    /// </summary>
    private static TemplateImportDependencyDto EntryFidelity(
        TemplateImportDependencyDto plan,
        TemplatePackageRegistryDto package,
        TemplatePackageRegistryDto? existing,
        Needs needs,
        List<TemplateImportIssueDto> warnings)
    {
        if (plan.Status is not ("missing" or "differs") || package.EntriesOmitted is not null)
        {
            return plan;
        }

        var existingCodes = (existing?.Entries ?? []).Select(e => e.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toAdd = package.Entries.Where(e => !existingCodes.Contains(e.Code)).ToList();
        if (toAdd.Count == 0)
        {
            return plan;
        }

        var location = $"registry {package.Code}";
        var problems = new List<string>();
        var inactive = toAdd.Where(e => !e.IsActive).Select(e => e.Code).Order(StringComparer.Ordinal).ToList();
        if (inactive.Count > 0)
        {
            warnings.Add(new TemplateImportIssueDto(
                "inactiveEntriesSkipped", location,
                "Неактивні записи не імпортуються (ручного способу зробити запис неактивним немає): " + string.Join(", ", Cap(inactive))));
            var required = needs.Entries.TryGetValue(package.Code, out var codes) ? codes : [];
            var requiredInactive = inactive.Where(required.Contains).ToList();
            if (requiredInactive.Count > 0)
            {
                problems.Add("inactiveEntryRequired: шаблону потрібні неактивні записи " + string.Join(", ", requiredInactive));
            }
        }

        var active = toAdd.Where(e => e.IsActive).ToList();
        if (active.Count > 1 || (active.Count > 0 && existingCodes.Count > 0))
        {
            warnings.Add(new TemplateImportIssueDto(
                "entryOrderNotPreserved", location,
                "Порядок нових записів ручний запис не задає: вони стануть у кінець переліку, порядок пакета не зберігається."));
        }

        var fieldUnits = package.Fields.ToDictionary(f => f.Code, StringComparer.Ordinal);
        var unitMismatch = active
            .SelectMany(e => e.Values.Select(v => (Entry: e.Code, Value: v)))
            .Where(x => x.Value.Unit is not null
                        && fieldUnits.TryGetValue(x.Value.Field, out var field)
                        && field.DataType != CellDataType.Unit
                        && !Same(field.Unit, x.Value.Unit))
            .Select(x => $"{x.Entry}.{x.Value.Field}")
            .ToList();
        if (unitMismatch.Count > 0)
        {
            problems.Add("entryValueUnitUnsupported: одиниця значення відрізняється від одиниці поля, ручний запис її не задає — "
                + string.Join(", ", Cap(unitMismatch)));
        }

        var additions = plan.Additions is null
            ? null
            : new TemplateImportAdditionsDto(
                plan.Additions.Total - inactive.Count,
                [.. plan.Additions.Items.Where(i => !inactive.Contains(i.StartsWith("entry:", StringComparison.Ordinal) ? i[6..] : string.Empty))]);

        return problems.Count == 0
            ? plan with { Additions = additions }
            : plan with
            {
                Status = "incompatible",
                Additions = additions,
                Reason = string.Join("; ", [.. plan.Reason is null ? [] : new[] { plan.Reason }, .. problems]),
            };
    }

    private static List<string> RequiredItems(
        IEnumerable<string> entries, IEnumerable<string> levels, IEnumerable<string> fields)
        => [.. entries.Order(StringComparer.Ordinal).Select(x => "entry:" + x)
            .Concat(levels.Order(StringComparer.Ordinal).Select(x => "level:" + x))
            .Concat(fields.Order(StringComparer.Ordinal).Select(x => "field:" + x))];

    // ── Залежності: типи й групи дозволів ───────────────────────────────────────

    private static TemplateImportDependencyDto PermitType(TemplatePackagePermitTypeDto package, TemplatePackagePermitTypeDto? existing)
    {
        string[] requiredBy = ["template"];
        if (existing is null)
        {
            var all = package.Tables.Select(t => "table:" + t.Code)
                .Concat(package.Fields.Select(x => $"field:{x.Registry}.{x.Field}"))
                .ToList();
            return new TemplateImportDependencyDto(
                package.Code, "missing", true, requiredBy, new TemplateImportAdditionsDto(all.Count, Cap(all)), [], [], 0, null);
        }

        var incompatible = new List<string>();
        var additions = new List<string>();
        var differences = new List<string>();
        if (package.Category != existing.Category)
        {
            incompatible.Add($"категорія {existing.Category} ≠ {package.Category}");
        }

        if (!Same(package.HeaderRegistry, existing.HeaderRegistry))
        {
            incompatible.Add($"реєстр шапки {existing.HeaderRegistry} ≠ {package.HeaderRegistry}");
        }

        var tables = existing.Tables.ToDictionary(t => t.Code, StringComparer.Ordinal);
        foreach (var table in package.Tables)
        {
            if (!tables.TryGetValue(table.Code, out var other))
            {
                additions.Add("table:" + table.Code);
            }
            else if (!Same(table.Registry, other.Registry))
            {
                incompatible.Add($"таблиця {table.Code}: реєстр {other.Registry} ≠ {table.Registry}");
            }
            else if (!SameJson(table, other))
            {
                differences.Add("table:" + table.Code);
            }
        }

        var fields = existing.Fields.ToDictionary(x => (x.Registry, x.Field));
        foreach (var field in package.Fields)
        {
            if (!fields.TryGetValue((field.Registry, field.Field), out var other))
            {
                additions.Add($"field:{field.Registry}.{field.Field}");
            }
            else if (!SameJson(field, other))
            {
                differences.Add($"field:{field.Registry}.{field.Field}");
            }
        }

        if (!SameJson(package.NameL10n, existing.NameL10n))
        {
            differences.Add("nameL10n");
        }

        var status = incompatible.Count > 0 ? "incompatible" : additions.Count + differences.Count > 0 ? "differs" : "same";

        // ⚠ Таблиця чи поле, яких бракує, — те, на що посилається шаблон (колонки-списки на реєстри типу): обов'язкові.
        return new TemplateImportDependencyDto(
            package.Code,
            status,
            true,
            requiredBy,
            additions.Count > 0 ? new TemplateImportAdditionsDto(additions.Count, Cap(additions)) : null,
            Cap(additions),
            Cap(differences),
            differences.Count,
            incompatible.Count > 0 ? string.Join("; ", incompatible) : null);
    }

    private static TemplateImportDependencyDto PermitGroup(TemplatePackagePermitGroupDto package, TemplatePackagePermitGroupDto? existing)
    {
        string[] requiredBy = ["template"];
        if (existing is null)
        {
            var all = package.Members.Select(m => "member:" + m.PermitType).ToList();
            return new TemplateImportDependencyDto(
                package.Code, "missing", true, requiredBy, new TemplateImportAdditionsDto(all.Count, Cap(all)), Cap(all), [], 0, null);
        }

        if (!Same(package.Registry, existing.Registry))
        {
            return new TemplateImportDependencyDto(
                package.Code, "incompatible", true, requiredBy, null, [], [], 0,
                $"реєстр групи {existing.Registry} ≠ {package.Registry}");
        }

        var members = existing.Members.Select(m => m.PermitType).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = package.Members.Where(m => !members.Contains(m.PermitType)).Select(m => "member:" + m.PermitType).ToList();
        var differences = new List<string>();
        if (!SameJson(package.NameL10n, existing.NameL10n) || !SameJson(package.DescriptionL10n, existing.DescriptionL10n))
        {
            differences.Add("nameL10n");
        }

        if (package.IsActive != existing.IsActive)
        {
            differences.Add($"isActive: {existing.IsActive} ≠ {package.IsActive}");
        }

        var status = additions.Count + differences.Count > 0 ? "differs" : "same";
        return new TemplateImportDependencyDto(
            package.Code, status, true, requiredBy,
            additions.Count > 0 ? new TemplateImportAdditionsDto(additions.Count, Cap(additions)) : null,
            Cap(additions), Cap(differences), differences.Count, null);
    }

    /// <summary>
    /// Згоди: обов'язкова відсутня залежність без <c>create</c> чи обов'язкова нестача наявної без <c>extend</c> — блокер;
    /// необов'язкові доповнення без згоди — попередження (імпорт іде далі, залежність не чіпається).
    /// </summary>
    private static void Accept(
        List<TemplateImportDependencyDto> dependencies,
        IReadOnlyList<string>? create,
        IReadOnlyList<string>? extend,
        string kind,
        List<TemplateImportIssueDto> blockers,
        List<TemplateImportIssueDto> warnings)
    {
        var creating = new HashSet<string>(create ?? [], StringComparer.OrdinalIgnoreCase);
        var extending = new HashSet<string>(extend ?? [], StringComparer.OrdinalIgnoreCase);

        foreach (var dependency in dependencies)
        {
            switch (dependency.Status)
            {
                case "missing" when !creating.Contains(dependency.Code):
                    if (dependency.Required)
                    {
                        blockers.Add(new TemplateImportIssueDto(
                            "dependencyNotAccepted", $"{kind} {dependency.Code}",
                            "Без згоди на створення шаблон не імпортується; потрібен для: " + string.Join(", ", dependency.RequiredBy)));
                    }

                    break;

                case "differs" when !extending.Contains(dependency.Code):
                    if (dependency.RequiredAdditions.Count > 0)
                    {
                        blockers.Add(new TemplateImportIssueDto(
                            "dependencyNotAccepted", $"{kind} {dependency.Code}",
                            "Бракує потрібного шаблону (" + string.Join(", ", dependency.RequiredAdditions)
                            + "); без згоди на доповнення шаблон не імпортується. Потрібен для: " + string.Join(", ", dependency.RequiredBy)));
                    }
                    else if (dependency.Additions is not null)
                    {
                        warnings.Add(new TemplateImportIssueDto(
                            "additionsSkipped", $"{kind} {dependency.Code}",
                            $"Без згоди на доповнення {dependency.Additions.Total.ToString(CultureInfo.InvariantCulture)} елемент(ів) не буде додано; шаблон без них працює."));
                    }

                    break;
            }

            if (dependency.ExistingDifferencesTotal > 0)
            {
                warnings.Add(new TemplateImportIssueDto(
                    "existingDiffers", $"{kind} {dependency.Code}",
                    "Наявне відрізняється від пакета й НЕ змінюється: " + string.Join(", ", dependency.ExistingDifferences)));
            }
        }
    }

    // ── Вирази ──────────────────────────────────────────────────────────────────

    private static void CheckExpressions(
        TemplatePackageVersionDto version, TemplatePackageGraph graph, IFormulaEngine formulaEngine, List<TemplateImportIssueDto> blockers)
    {
        var scope = new ExpressionScope(formulaEngine, PublishChecks.Snapshot(graph.Version), TypeContext: null, UnitContext: null);
        foreach (var sheet in version.Sheets)
        {
            foreach (var table in sheet.Tables)
            {
                if (!graph.Tables.TryGetValue((sheet.Code, table.Code), out var tableDef))
                {
                    continue;
                }

                int? ColumnId(string? code)
                    => code is not null && graph.Columns.TryGetValue((sheet.Code, table.Code, code), out var c) ? c.Id : null;

                foreach (var formula in table.Formulas)
                {
                    var site = new ExpressionSite(tableDef.Id, formula.RowKey, ColumnId(formula.Column));
                    Check(formula.Expression, formula.Dialect, site, scope, $"{sheet.Code}/{table.Code} формула {formula.Scope} {formula.Column ?? formula.RowKey}", blockers);
                }

                foreach (var rule in table.ValidationRules)
                {
                    var site = new ExpressionSite(tableDef.Id, null, ColumnId(rule.Column));
                    Check(rule.Expression, ExpressionDialect.Template, site, scope, $"{sheet.Code}/{table.Code} правило {rule.Code}", blockers);
                }
            }
        }
    }

    private static void Check(
        string expression, ExpressionDialect dialect, ExpressionSite site, ExpressionScope scope, string location,
        List<TemplateImportIssueDto> blockers)
    {
        var diagnostics = new List<ExpressionDiagnostic>();
        if ((expression?.Length ?? 0) > Domain.Entities.Configuration.FormulaDef.MaxExpressionLength)
        {
            blockers.Add(new TemplateImportIssueDto("expressionInvalid", location, "Вираз довший за межу колонки."));
            return;
        }

        PublishChecks.CheckExpression(expression ?? string.Empty, dialect, site, scope, diagnostics);
        if (diagnostics.Count > 0)
        {
            blockers.Add(new TemplateImportIssueDto("expressionInvalid", location, $"«{expression}»: {diagnostics[0].Message}"));
        }
    }

    // ── SSRS ────────────────────────────────────────────────────────────────────

    private static TemplateImportSsrsImpactDto SsrsImpact(
        TemplatePackageVersionDto version, IReadOnlyList<TemplateImportExistingVersion> existing)
    {
        var published = existing
            .Where(v => v.Status is TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated && v.Content is not null)
            .Select(v => v.Content!)
            .ToList();

        static IEnumerable<(string Key, CellDataType Type)> Columns(TemplatePackageVersionDto v)
            => v.Sheets.SelectMany(s => s.Tables.SelectMany(t => t.Columns.Select(c => ($"{s.Code}/{t.Code}/{c.Code}", c.DataType))));

        static IEnumerable<string> Tables(TemplatePackageVersionDto v)
            => v.Sheets.SelectMany(s => s.Tables.Select(t => $"{s.Code}/{t.Code}"));

        var old = new Dictionary<string, CellDataType>(StringComparer.Ordinal);
        foreach (var (key, type) in published.SelectMany(Columns))
        {
            old[key] = type; // ⚠ остання опублікована перемагає — у неї та родина, з якою порівняє публікація
        }

        var current = Columns(version).ToDictionary(c => c.Key, c => c.Type, StringComparer.Ordinal);
        var oldTables = published.SelectMany(Tables).ToHashSet(StringComparer.Ordinal);
        var newTables = Tables(version).ToHashSet(StringComparer.Ordinal);

        return new TemplateImportSsrsImpactDto(
            Cap([.. current.Keys.Where(k => !old.ContainsKey(k)).Order(StringComparer.Ordinal)]),
            Cap([.. old.Keys.Where(k => !current.ContainsKey(k)).Order(StringComparer.Ordinal)]),
            [.. current
                .Where(c => old.TryGetValue(c.Key, out var was) && PublishChecks.StorageFamily(was) != PublishChecks.StorageFamily(c.Value))
                .Select(c => $"{c.Key}: {old[c.Key]} → {c.Value}")
                .Order(StringComparer.Ordinal)],
            [.. oldTables.Where(t => !newTables.Contains(t)).Order(StringComparer.Ordinal)],
            [.. version.Sheets.SelectMany(s => s.Tables
                    .Where(t => t.Columns.Count > StableViewColumnCeiling)
                    .Select(t => $"{s.Code}/{t.Code}: {t.Columns.Count.ToString(CultureInfo.InvariantCulture)}"))]);
    }

    // ── Дрібне ──────────────────────────────────────────────────────────────────

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameJson<T>(T a, T b)
        => string.Equals(
            JsonSerializer.Serialize(a, ExportTemplatePackageHandler.SerializerOptions),
            JsonSerializer.Serialize(b, ExportTemplatePackageHandler.SerializerOptions),
            StringComparison.Ordinal);

    private static List<string> Cap(IEnumerable<string> items) => [.. items.Take(ListCap)];
}
