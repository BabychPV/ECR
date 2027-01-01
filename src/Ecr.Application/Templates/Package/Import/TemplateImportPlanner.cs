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
    /// <param name="inaccessible">
    /// Наявні залежності, які викликачу читати заборонено: у звіті лише статус <c>inaccessible</c> без вмісту й порівняння.
    /// </param>
    /// <returns>Звіт із <c>outcome</c> <c>planned</c>, <c>blocked</c> або <c>unchanged</c>.</returns>
    public static TemplateImportReportDto Plan(
        TemplatePackageDto package,
        TemplateImportState state,
        TemplateImportAcceptDto? accept,
        IFormulaEngine? formulaEngine,
        TemplateImportInaccessible? inaccessible = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(state);

        var blockers = new List<TemplateImportIssueDto>();
        var warnings = new List<TemplateImportIssueDto>();
        var renames = new List<TemplateImportRenameDto>();

        // The hash is of the file as it came; everything below sees the roles a package from before them gets back.
        var packageSha = PackageSha256(package);
        (package, var undecidedRoles) = TemplatePackageFormerRoles.Fill(package);
        var version = TemplatePackageFormerReaderRules.Fill(package.TemplateVersion);

        // ── Шаблон і номер версії ───────────────────────────────────────────────
        var mode = state.TemplateExists ? "newVersionOfExisting" : "new";
        var identicalDraft = state.Versions.Any(v =>
            v.Status == TemplateVersionStatus.Draft
            && string.Equals(v.Version, version.Version, StringComparison.Ordinal)
            && v.Content is not null
            && SameJson(version.CalculationBindings is null ? v.Content with { CalculationBindings = null } : v.Content, version));

        var targetVersion = version.Version;
        string? requestedVersion = null;
        if (!identicalDraft && state.Versions.Any(v => string.Equals(v.Version, version.Version, StringComparison.Ordinal)))
        {
            targetVersion = NextFreeVersion(version.Version, state.Versions.Select(v => v.Version));
            requestedVersion = version.Version;
            renames.Add(new TemplateImportRenameDto("version", version.Version, targetVersion));
            warnings.Add(TemplateImportMessages.Issue(
                "versionRenamed", "versionRenamed", package.Template.Code,
                $"Версія {version.Version} уже є в шаблоні; чернетку буде створено як {targetVersion}.",
                ("from", version.Version), ("to", targetVersion)));
        }

        // ── Одиниці й методології: лише посилання ───────────────────────────────
        var units = new HashSet<string>(state.UnitCodes, StringComparer.OrdinalIgnoreCase);
        foreach (var unit in package.Dependencies.Units.Where(u => !units.Contains(u.Code)))
        {
            blockers.Add(TemplateImportMessages.Issue(
                "missingUnit", "missingUnit", unit.Code, $"Одиниці «{unit.Code}» немає в каталозі.", ("code", unit.Code)));
        }

        // ⚠ Методології прив'язок (D-588) — теж, навіть якщо пакет «забув» їх у залежностях.
        var methodologies = new HashSet<string>(state.MethodologyCodes, StringComparer.Ordinal);
        foreach (var methodology in package.Dependencies.Methodologies.Select(m => m.Code)
                     .Concat((version.CalculationBindings ?? []).Select(b => b.Methodology))
                     .Distinct(StringComparer.Ordinal)
                     .Where(code => !methodologies.Contains(code)))
        {
            blockers.Add(TemplateImportMessages.Issue(
                "missingMethodology", "missingMethodology", methodology,
                $"Методології «{methodology}» немає: спершу імпортуйте пакет методологій.", ("code", methodology)));
        }

        var (bindingCount, bindingsByMethodology) = TemplateImportBindingPlan.Check(package, state, blockers, warnings);

        // ── Залежності ──────────────────────────────────────────────────────────
        inaccessible ??= TemplateImportInaccessible.None;
        var needs = Needs.Of(package);
        var permits = new PermitContext(package, state, needs, inaccessible.Registries);
        var registries = package.Dependencies.Registries
            .Select(r => Registry(r, state.Registries.FirstOrDefault(e => Same(e.Code, r.Code)), needs, inaccessible.Registries))
            .Select(r => permits.Owned.TryGetValue(r.Code, out var owner) ? r with { OwnedBy = owner } : permits.RefersToMissingOwned(r))
            .ToList();
        var permitTypes = package.Dependencies.PermitTypes
            .Select(p => PermitType(p, state.PermitTypes.FirstOrDefault(e => Same(e.Code, p.Code)), permits))
            .ToList();
        var permitGroups = package.Dependencies.PermitGroups
            .Select(g => PermitGroup(g, state.PermitGroups.FirstOrDefault(e => Same(e.Code, g.Code)), permits))
            .ToList();

        // ⛔ Наявна залежність, яку викликачу читати заборонено: жодного порівняння з пакетом (воно розкрило б вміст) —
        // лише статус `inaccessible`. Заміна ДО перевірки записів і згод, щоб ні вони, ні їхні попередження нічого не розкрили.
        registries = [.. registries.Select(r => inaccessible.Registries.Contains(r.Code) ? Inaccessible(r) with { OwnedBy = r.OwnedBy } : r)];
        permitTypes = [.. permitTypes.Select(t => inaccessible.PermitTypes.Contains(t.Code) ? Inaccessible(t) : t)];
        permitGroups = [.. permitGroups.Select(g => inaccessible.PermitGroups.Contains(g.Code) ? Inaccessible(g) : g)];

        // ⛔ Реєстри типів і груп дозволів пише ручний шлях типу чи групи (публікація, створення групи), а не запис довідників:
        // їхні рішення, згоди й блокери — на власникові; рядок реєстру лише показує, що з ним станеться.
        registries = [.. registries.Select(r => r.OwnedBy is not null
            ? r
            : EntryFidelity(
                r,
                package.Dependencies.Registries.First(p => Same(p.Code, r.Code)),
                state.Registries.FirstOrDefault(e => Same(e.Code, r.Code)),
                needs,
                warnings))];

        Accept([.. registries.Where(r => r.OwnedBy is null)], accept?.CreateRegistries, accept?.ExtendRegistries, "registry", blockers, warnings);
        Accept(permitTypes, accept?.CreatePermitTypes, accept?.ExtendPermitTypes, "permitType", blockers, warnings);

        // ⚠ Групи типів дозволів — під тими самими згодами, що й типи (окремих переліків формат запиту не має).
        Accept(permitGroups, accept?.CreatePermitTypes, accept?.ExtendPermitTypes, "permitGroup", blockers, warnings);
        GroupMembersAccepted(permitTypes, permitGroups, accept, blockers);

        // Причини несумісності — у структурованому вигляді (ключ + параметри); `Reason` лишається запасним текстом.
        registries = [.. registries.Select(DecodeReasons)];
        permitTypes = [.. permitTypes.Select(DecodeReasons)];
        permitGroups = [.. permitGroups.Select(DecodeReasons)];

        foreach (var denied in registries.Concat(permitTypes).Concat(permitGroups).Where(d => d.Status == InaccessibleStatus))
        {
            blockers.Add(TemplateImportMessages.Issue(
                "dependencyInaccessible", "dependencyInaccessible", denied.Code,
                "Залежність уже є в базі, але вам не можна її читати: порівняння неможливе.", ("code", denied.Code)));
        }

        foreach (var incompatible in registries.Where(r => r.OwnedBy is null).Concat(permitTypes).Concat(permitGroups)
                     .Where(d => d.Status == "incompatible"))
        {
            blockers.Add(TemplateImportMessages.Issue(
                "incompatibleDependency", "incompatibleDependency", incompatible.Code, incompatible.Reason ?? string.Empty,
                ("code", incompatible.Code), ("count", TemplateImportMessages.Num(incompatible.Reasons.Count))));
        }

        // ── Структура й вирази ──────────────────────────────────────────────────
        var structureProblems = new List<TemplateImportIssueDto>();
        var graph = TemplatePackageGraph.Build(version, structureProblems);
        blockers.AddRange(structureProblems);
        if (formulaEngine is null)
        {
            warnings.Add(TemplateImportMessages.Issue(
                "expressionsNotChecked", "expressionsNotChecked", package.Template.Code, "Рушій виразів недоступний: вирази перевірить публікація."));
        }
        else
        {
            CheckExpressions(version, graph, formulaEngine, blockers);
        }

        foreach (var relation in version.Relations.Where(r => r.IsActive))
        {
            // The same answer as saving the relation gives (F332).
            if (MethodologyResultReads.OfRelation(
                    relation.Code, relation.RelationKind, relation.MatchJson, relation.MapJson,
                    graph.Tables.GetValueOrDefault((relation.Source.Sheet, relation.Source.Table)),
                    graph.Tables.GetValueOrDefault((relation.Target.Sheet, relation.Target.Table))) is { } reads)
            {
                blockers.Add(TemplateImportMessages.Finding("publishCheck", "publishCheck", $"relation {relation.Code}", reads.Message, reads));
            }
        }

        // ── Зв'язки: код унікальний по всій системі — зайнятий отримує суфікс (як у клоні) ──────────────
        var taken = new HashSet<string>(state.TakenRelationCodes, StringComparer.OrdinalIgnoreCase);
        foreach (var relation in version.Relations.Where(r => taken.Contains(r.Code)))
        {
            renames.Add(new TemplateImportRenameDto("relation", relation.Code, relation.Code + "_v<id нової версії>"));
        }

        AddDependencyNotes(package, registries, permitTypes, warnings);

        if (TemplatePackageFormerReaderRules.AppliedTo(package.TemplateVersion) is { Count: > 0 } formerRules)
        {
            var formerTables = TemplateImportMessages.List(formerRules);
            warnings.Add(TemplateImportMessages.Issue(
                "formerReaderRules", "formerReaderRules", package.Template.Code,
                $"The package has no source reader settings for the tables {formerTables}: the former rules are applied.", ("tables", formerTables)));
        }

        if (undecidedRoles.Count > 0)
        {
            var fields = TemplateImportMessages.List(undecidedRoles);
            warnings.Add(TemplateImportMessages.Issue(
                "formerRolesUndecided", "formerRolesUndecided", package.Template.Code,
                $"The package is from before the field roles and the role of these can't be decided: {fields}.", ("fields", fields)));
        }

        foreach (var warning in package.Warnings ?? [])
        {
            warnings.Add(TemplateImportMessages.Issue(
                "packageWarning", "packageWarning", package.Template.Code, warning, ("message", warning)));
        }

        var ssrs = state.TemplateExists ? SsrsImpact(version, state.Versions) : null;
        if (ssrs is not null)
        {
            foreach (var change in ssrs.TypeFamilyChanges)
            {
                warnings.Add(TemplateImportMessages.Issue(
                    "publishWillFail", "publishWillFail", change, "Зміна родини типу колонки: публікацію буде відхилено (D-478).", ("change", change)));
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
            tables.Sum(t => t.Formulas.Count))
        {
            CalculationBindings = bindingCount,
            CalculationBindingsByMethodology = bindingsByMethodology,
        };

        var outcome = identicalDraft ? "unchanged" : blockers.Count > 0 ? "blocked" : "planned";

        return new TemplateImportReportDto(
            DryRun: true,
            Applied: false,
            outcome,
            PlanHash(packageSha, inaccessible.Strip(state)),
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

    /// <summary>
    /// Мовчазні місця переносу, які людина має бачити ДО згоди: правила довідника, що створюється, перевіряються лише при
    /// записі (перевірка потребує описів усіх довідників у пам'яті й тут недоступна без запису), а неактивні перевірки й
    /// значення «лише для типу» наявного в пакеті типу дозволу не переносяться.
    /// </summary>
    private static void AddDependencyNotes(
        TemplatePackageDto package,
        List<TemplateImportDependencyDto> registries,
        List<TemplateImportDependencyDto> permitTypes,
        List<TemplateImportIssueDto> warnings)
    {
        foreach (var plan in registries.Where(r => r.Status == "missing" && r.OwnedBy is null))
        {
            var registry = package.Dependencies.Registries.FirstOrDefault(r => Same(r.Code, plan.Code));
            if (registry?.Rules is { Count: > 0 } rules)
            {
                warnings.Add(TemplateImportMessages.Issue(
                    "registryRulesValidatedOnApply", "registryRulesValidatedOnApply", "registry " + plan.Code,
                    $"Правил у довіднику, що створюється: {rules.Count.ToString(CultureInfo.InvariantCulture)}; їхні вирази перевірить запис, а не цей план.",
                    ("code", plan.Code), ("count", TemplateImportMessages.Num(rules.Count))));
            }
        }

        var byCode = package.Dependencies.Registries.ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var plan in permitTypes.Where(t => t.Status is "missing" or "differs"))
        {
            var type = package.Dependencies.PermitTypes.FirstOrDefault(t => Same(t.Code, plan.Code));
            if (type is null)
            {
                continue;
            }

            var ruleRegistries = type.Tables.Select(t => t.Registry).Append(type.HeaderRegistry)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var inactiveRules = ruleRegistries.Sum(code => byCode.TryGetValue(code, out var r) ? (r.Rules ?? []).Count(x => !x.IsActive) : 0);
            var inactiveChoices = type.Fields
                .Where(f => f.ListScope == PermitListScope.TypeOnly && f.ListRegistry is not null)
                .Select(f => f.ListRegistry!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Sum(code => byCode.TryGetValue(code, out var l) ? l.Entries.Count(e => !e.IsActive) : 0);
            if (inactiveRules + inactiveChoices > 0)
            {
                warnings.Add(TemplateImportMessages.Issue(
                    "permitInactiveItemsSkipped", "permitInactiveItemsSkipped", "permitType " + plan.Code,
                    $"Неактивні не переносяться: перевірок — {inactiveRules.ToString(CultureInfo.InvariantCulture)}, "
                    + $"значень списків «лише для типу» — {inactiveChoices.ToString(CultureInfo.InvariantCulture)}.",
                    ("code", plan.Code), ("rules", TemplateImportMessages.Num(inactiveRules)), ("choices", TemplateImportMessages.Num(inactiveChoices))));
            }
        }
    }

    private static TemplateImportDependencyDto DecodeReasons(TemplateImportDependencyDto dependency)
    {
        if (dependency.Reason is null)
        {
            return dependency;
        }

        var parts = dependency.Reason.Split("; ", StringSplitOptions.RemoveEmptyEntries);

        return dependency with
        {
            Reason = string.Join("; ", parts.Select(TemplateImportMessages.Plain)),
            Reasons = [.. parts.Select(TemplateImportMessages.Decode)],
        };
    }

    /// <summary>Статус залежності, яку викликач не має права читати.</summary>
    public const string InaccessibleStatus = "inaccessible";

    private static TemplateImportDependencyDto Inaccessible(TemplateImportDependencyDto plan)
        => new(plan.Code, InaccessibleStatus, plan.Required, plan.RequiredBy, null, [], [], 0,
            TemplateImportMessages.Reason("dependencyInaccessible", "the dependency is not open for reading"));

    /// <summary>
    /// Registries that only the database names: a field there refers to another registry than in the package. The report of such a
    /// difference names them, so the person's right to see them is asked first.
    /// </summary>
    /// <param name="package">Package.</param>
    /// <param name="state">State of the database.</param>
    internal static IEnumerable<string> RegistriesReferredElsewhere(TemplatePackageDto package, TemplateImportState state)
        => package.Dependencies.Registries
            .SelectMany(r => (state.Registries.FirstOrDefault(e => Same(e.Code, r.Code))?.Fields ?? [])
                .Where(other => other.RefRegistry is not null
                                && r.Fields.Any(f => string.Equals(f.Code, other.Code, StringComparison.Ordinal)
                                                     && f.DataType == other.DataType && !Same(f.RefRegistry, other.RefRegistry))))
            .Select(f => f.RefRegistry!)
            .Where(code => !state.Registries.Any(e => Same(e.Code, code)))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static TemplateImportDependencyDto Registry(
        TemplatePackageRegistryDto package, TemplatePackageRegistryDto? existing, Needs needs, IReadOnlySet<string> unseen)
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
                    TemplateImportMessages.Reason(
                        "registryEntriesMissingInPackage", "потрібних шаблону записів немає в пакеті: " + string.Join(", ", absent),
                        ("entries", TemplateImportMessages.List(absent))));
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
            incompatible.Add(TemplateImportMessages.Reason("registryHierarchyDiffers", "наявний довідник плоский, а пакет — ієрархічний"));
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
                incompatible.Add(TemplateImportMessages.Reason(
                    "registryFieldTypeDiffers", $"поле {field.Code}: тип {other.DataType} ≠ {field.DataType}",
                    ("field", field.Code), ("existing", other.DataType.ToString()), ("package", field.DataType.ToString())));
            }
            else if (!Same(field.RefRegistry, other.RefRegistry) && other.RefRegistry is { } hidden && unseen.Contains(hidden))
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "registryFieldRefDiffersHidden",
                    $"field {field.Code}: refers to another registry in the database than in the package ({field.RefRegistry ?? "—"})",
                    ("field", field.Code), ("package", field.RefRegistry ?? "—")));
            }
            else if (!string.Equals(field.RefRegistry, other.RefRegistry, StringComparison.OrdinalIgnoreCase))
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "registryFieldRefDiffers", $"поле {field.Code}: посилання на {other.RefRegistry ?? "—"} ≠ {field.RefRegistry ?? "—"}",
                    ("field", field.Code), ("existing", other.RefRegistry ?? "—"), ("package", field.RefRegistry ?? "—")));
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
                incompatible.Add(TemplateImportMessages.Reason(
                    "registryEntriesUnavailable", "потрібних шаблону записів немає ні в пакеті, ні в базі: " + string.Join(", ", unavailable),
                    ("entries", TemplateImportMessages.List(unavailable))));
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
            warnings.Add(TemplateImportMessages.Issue(
                "inactiveEntriesSkipped", "inactiveEntriesSkipped", location,
                "Неактивні записи не імпортуються (ручного способу зробити запис неактивним немає): " + string.Join(", ", Cap(inactive)),
                ("code", package.Code), ("entries", TemplateImportMessages.List(Cap(inactive))), ("count", TemplateImportMessages.Num(inactive.Count))));
            var required = needs.Entries.TryGetValue(package.Code, out var codes) ? codes : [];
            var requiredInactive = inactive.Where(required.Contains).ToList();
            if (requiredInactive.Count > 0)
            {
                problems.Add(TemplateImportMessages.Reason(
                    "inactiveEntryRequired", "шаблону потрібні неактивні записи " + string.Join(", ", requiredInactive),
                    ("entries", TemplateImportMessages.List(requiredInactive))));
            }
        }

        var active = toAdd.Where(e => e.IsActive).ToList();
        if (active.Count > 1 || (active.Count > 0 && existingCodes.Count > 0))
        {
            warnings.Add(TemplateImportMessages.Issue(
                "entryOrderNotPreserved", "entryOrderNotPreserved", location,
                "Порядок нових записів ручний запис не задає: вони стануть у кінець переліку, порядок пакета не зберігається.",
                ("code", package.Code)));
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
            problems.Add(TemplateImportMessages.Reason(
                "entryValueUnitUnsupported",
                "одиниця значення відрізняється від одиниці поля, ручний запис її не задає — " + string.Join(", ", Cap(unitMismatch)),
                ("values", TemplateImportMessages.List(Cap(unitMismatch)))));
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

    /// <summary>Те, що плану типів і груп дозволів потрібно знати про пакет і базу.</summary>
    private sealed class PermitContext
    {
        private readonly Dictionary<string, int> _units = new(StringComparer.OrdinalIgnoreCase);

        public PermitContext(TemplatePackageDto package, TemplateImportState state, Needs needs, IReadOnlySet<string> unseen)
        {
            Unseen = unseen;
            Owned = TemplateImportPermits.Ownership(package);
            PackageRegistries = package.Dependencies.Registries
                .GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            StateRegistries = state.Registries
                .GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            OpenDrafts = new HashSet<string>(state.OpenDraftPermitTypes ?? [], StringComparer.OrdinalIgnoreCase);
            PackageTypes = package.Dependencies.PermitTypes
                .GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            StateTypes = state.PermitTypes
                .GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            Needs = needs;
            TemplateTargets = package.TemplateVersion.HeaderFields.Select(f => f.LookupRegistry)
                .Concat(package.TemplateVersion.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Select(c => c.LookupRegistry))
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Registries the person may not read: their codes and entries stay out of the reasons.</summary>
        public IReadOnlySet<string> Unseen { get; }

        public Dictionary<string, string> Owned { get; }

        public Dictionary<string, TemplatePackageRegistryDto> PackageRegistries { get; }

        public Dictionary<string, TemplatePackageRegistryDto> StateRegistries { get; }

        public HashSet<string> OpenDrafts { get; }

        public Dictionary<string, TemplatePackagePermitTypeDto> PackageTypes { get; }

        public Dictionary<string, TemplatePackagePermitTypeDto> StateTypes { get; }

        public Needs Needs { get; }

        /// <summary>Довідники, на які посилаються колонки-списки й поля шапки самого шаблону.</summary>
        public HashSet<string> TemplateTargets { get; }

        /// <summary>
        /// ⚠ План не знає Id одиниць: умовний Id за кодом, однаковий для обох сторін порівняння (розбіжність одиниці видно,
        /// відсутню одиницю ловить блокер <c>missingUnit</c>).
        /// </summary>
        public int? Unit(string code)
        {
            if (!_units.TryGetValue(code, out var id))
            {
                _units[code] = id = _units.Count + 1;
            }

            return id;
        }

        /// <summary>
        /// <c>registryRefersToPermitRegistry</c>: звичайний довідник, якого бракує чи який доповнюється, посилається новим полем
        /// на реєстр типу чи групи, якого ще немає. Довідники пишуться ДО типів і груп — посилання не мало б цілі.
        /// </summary>
        public TemplateImportDependencyDto RefersToMissingOwned(TemplateImportDependencyDto plan)
        {
            if (plan.Status is not ("missing" or "differs") || !PackageRegistries.TryGetValue(plan.Code, out var registry))
            {
                return plan;
            }

            var existing = StateRegistries.GetValueOrDefault(plan.Code);
            var targets = registry.Fields
                .Where(f => f.RefRegistry is not null
                            && Owned.ContainsKey(f.RefRegistry)
                            && !StateRegistries.ContainsKey(f.RefRegistry)
                            && (existing is null || !existing.Fields.Any(x => Same(x.Code, f.Code))))
                .Select(f => $"{f.Code} → {f.RefRegistry}")
                .ToList();
            return targets.Count == 0
                ? plan
                : plan with
                {
                    Status = "incompatible",
                    Reason = string.Join("; ", [.. plan.Reason is null ? [] : new[] { plan.Reason },
                        TemplateImportMessages.Reason(
                            "registryRefersToPermitRegistry",
                            "поле посилається на реєстр типу чи групи дозволів, якого ще немає: " + string.Join(", ", targets),
                            ("fields", TemplateImportMessages.List(targets)))]),
                };
        }
    }

    /// <summary>
    /// Тип дозволу: відсутній — створення ручним шляхом (заведення → чернетка зі складом із реєстрів пакета → публікація);
    /// наявний — лише ДОДАВАННЯ відсутніх таблиць, стовпців, перевірок і значень списків новою версією. Те, чого ручний шлях
    /// безпечно не виразить, — <c>incompatible</c> з кодом причини, без наближень.
    /// </summary>
    private static TemplateImportDependencyDto PermitType(
        TemplatePackagePermitTypeDto package, TemplatePackagePermitTypeDto? existing, PermitContext context)
    {
        string[] requiredBy = ["template"];
        var incompatible = TemplateImportPermits.CodeMismatches(package);
        var packageProblems = new List<string>();
        var content = TemplateImportPermits.Build(package, context.PackageRegistries, context.Unit, packageProblems);

        if (existing is null)
        {
            // ⛔ Реєстр типу вже є, а типу немає: публікація відмовила б (код зайнятий), а «полагодити» чужий реєстр не можна.
            foreach (var code in TemplateImportPermits.OwnedRegistries(package).Where(context.StateRegistries.ContainsKey))
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "permitRegistryExists", $"реєстр {code} уже є, а типу {package.Code} немає", ("registry", code), ("owner", package.Code)));
            }

            if (package.Status == PermitTypeStatus.Draft)
            {
                // Ніколи не опублікований тип у базі — лише рядок типу й порожня шапка: так його й створюємо (без публікації).
                if (package.Tables.Count > 0 || package.Fields.Any(f => !Same(f.Registry, package.HeaderRegistry)))
                {
                    incompatible.Add(TemplateImportMessages.Reason(
                        "permitDraftWithTables", "тип у стані чернетки не може мати таблиць у реєстрах", ("type", package.Code)));
                }
            }
            else
            {
                incompatible.AddRange(packageProblems);
                if (packageProblems.Count == 0 && TemplateImportPermits.Check(package.Code, content, null) is { } invalid)
                {
                    incompatible.Add(invalid);
                }

                incompatible.AddRange(ChoiceCodes(package, context, existingType: false));
            }

            var all = Items(content, package.Status == PermitTypeStatus.Draft);
            return new TemplateImportDependencyDto(
                package.Code,
                incompatible.Count > 0 ? "incompatible" : "missing",
                true,
                requiredBy,
                new TemplateImportAdditionsDto(all.Count, Cap(all)),
                [],
                [],
                0,
                incompatible.Count > 0 ? string.Join("; ", incompatible) : null);
        }

        if (package.Category != existing.Category)
        {
            incompatible.Add(TemplateImportMessages.Reason(
                "permitCategoryDiffers", $"категорія {existing.Category} ≠ {package.Category}",
                ("existing", existing.Category.ToString()), ("package", package.Category.ToString())));
        }

        if (!Same(package.HeaderRegistry, existing.HeaderRegistry))
        {
            incompatible.Add(TemplateImportMessages.Reason(
                "permitRegistryCodeMismatch", $"реєстр шапки {existing.HeaderRegistry} ≠ {package.HeaderRegistry}",
                ("where", "header"), ("actual", package.HeaderRegistry), ("expected", existing.HeaderRegistry)));
        }

        var existingTables = existing.Tables.ToDictionary(t => t.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var table in package.Tables)
        {
            if (existingTables.TryGetValue(table.Code, out var other) && !Same(table.Registry, other.Registry))
            {
                incompatible.Add(context.Unseen.Contains(other.Registry)
                    ? TemplateImportMessages.Reason(
                        "permitRegistryCodeMismatchHidden",
                        $"table {table.Code}: registry {table.Registry} of the package is not the registry of this table in the database",
                        ("where", "table:" + table.Code), ("actual", table.Registry))
                    : TemplateImportMessages.Reason(
                        "permitRegistryCodeMismatch", $"table {table.Code}: registry {other.Registry} instead of {table.Registry}",
                        ("where", "table:" + table.Code), ("actual", table.Registry), ("expected", other.Registry)));
            }
        }

        // ⛔ Тип є, а його реєстрів немає: не «ремонтуємо» частково — несумісність.
        var existingProblems = new List<string>();
        var current = TemplateImportPermits.Build(existing, context.StateRegistries, context.Unit, existingProblems);
        incompatible.AddRange(existingProblems.Select(p => p.Replace("permitRegistryMissing", "permitTypeRegistryMissing", StringComparison.Ordinal)));

        var differences = new List<string>();
        var additions = new List<string>();
        if (existing.Status == PermitTypeStatus.Published && incompatible.Count == 0)
        {
            var merged = TemplateImportPermits.Merge(current, content, TemplateImportPermits.InactiveOf(existing, context.StateRegistries));
            differences.AddRange(merged.Differences);
            additions.AddRange(merged.Additions);
            if (additions.Count > 0)
            {
                incompatible.AddRange(packageProblems);
                if (context.OpenDrafts.Contains(package.Code))
                {
                    incompatible.Add(TemplateImportMessages.Reason(
                        "permitTypeDraftOpen", $"у типу {package.Code} відкрита чернетка нової версії — доповнення її не перезапише", ("type", package.Code)));
                }

                // Нові таблиці й списки типу — нові реєстри: їхні коди мусять бути вільні.
                var known = TemplateImportPermits.OwnedRegistries(existing).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var code in TemplateImportPermits.OwnedRegistries(package)
                             .Where(c => !known.Contains(c) && context.StateRegistries.ContainsKey(c)))
                {
                    incompatible.Add(TemplateImportMessages.Reason(
                        "permitRegistryExists", $"реєстр {code} уже є, але не належить типу {package.Code}", ("registry", code), ("owner", package.Code)));
                }

                if (incompatible.Count == 0 && TemplateImportPermits.Check(package.Code, merged.Content, current) is { } invalid)
                {
                    incompatible.Add(invalid);
                }
            }

            incompatible.AddRange(ChoiceCodes(package, context, existingType: true));
            LeaveOutClosedLists(existing, context, additions, differences);
        }
        else if (existing.Status == PermitTypeStatus.Draft)
        {
            // Ніколи не опублікований наявний тип: його чернетка — чужа незавершена робота, імпорт її не публікує.
            additions.AddRange(Items(content, draft: package.Status == PermitTypeStatus.Draft));
            if (additions.Count > 0)
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "permitTypeNotPublished", $"тип {package.Code} у базі ще не опублікований — доповнити його імпортом не можна", ("type", package.Code)));
            }
        }

        if (!SameJson(package.NameL10n, existing.NameL10n) && !differences.Contains("nameL10n"))
        {
            differences.Add("nameL10n");
        }

        // ⚠ Обов'язкова лише таблиця, реєстр якої — ціль колонки-списку чи поля шапки шаблону; решта доповнень необов'язкова.
        var required = package.Tables
            .Where(t => context.TemplateTargets.Contains(t.Registry) && additions.Contains("table:" + t.Code, StringComparer.OrdinalIgnoreCase))
            .Select(t => "table:" + t.Code)
            .ToList();
        var status = incompatible.Count > 0 ? "incompatible" : additions.Count + differences.Count > 0 ? "differs" : "same";
        return new TemplateImportDependencyDto(
            package.Code,
            status,
            true,
            requiredBy,
            additions.Count > 0 ? new TemplateImportAdditionsDto(additions.Count, Cap(additions)) : null,
            Cap(required),
            Cap(differences),
            differences.Count,
            incompatible.Count > 0 ? string.Join("; ", incompatible) : null);
    }

    /// <summary>
    /// F427: which values of a list the database has, lacks or switched off is told only to a person who may read the list. The list itself is in
    /// the report as inaccessible and blocks the import.
    /// </summary>
    private static void LeaveOutClosedLists(
        TemplatePackagePermitTypeDto existing, PermitContext context, List<string> additions, List<string> differences)
    {
        foreach (var field in existing.Fields.Where(f => f.ListRegistry is not null && context.Unseen.Contains(f.ListRegistry)))
        {
            foreach (var table in existing.Tables.Where(t => Same(t.Registry, field.Registry)))
            {
                bool Told(string item) => item.StartsWith($"choice:{table.Code}.{field.Field}=", StringComparison.OrdinalIgnoreCase);
                additions.RemoveAll(Told);
                differences.RemoveAll(Told);
            }
        }
    }

    /// <summary>Перелік того, що створить тип: таблиці, стовпці, перевірки, значення списків.</summary>
    private static List<string> Items(Ecr.Application.Permits.Dto.PermitTypeContent content, bool draft)
        => draft
            ? []
            : [.. content.Tables.SelectMany(t => new[] { "table:" + t.Code }
                .Concat(t.Columns.Select(c => $"column:{t.Code}.{c.Code}"))
                .Concat(t.Rules.Select(r => $"rule:{t.Code}.{r.Code}"))
                .Concat(t.Columns.SelectMany(c => (c.Choices ?? []).Select(x => $"choice:{t.Code}.{c.Code}={x}"))))
                .Concat(content.Rules.Select(r => "rule:" + r.Code))];

    /// <summary>
    /// <c>permitChoiceCodeNotReproducible</c>: шаблон посилається на записи списку «лише для типу» за кодом, а публікація дає
    /// значенням власні коди (<c>V001</c>, …). Для нового списку код має збігтися з тим, що дасть публікація; для наявного —
    /// запис мусить уже бути.
    /// </summary>
    private static IEnumerable<string> ChoiceCodes(TemplatePackagePermitTypeDto package, PermitContext context, bool existingType)
    {
        foreach (var field in package.Fields.Where(f => f.ListScope == PermitListScope.TypeOnly && f.ListRegistry is not null))
        {
            if (!context.Needs.Entries.TryGetValue(field.ListRegistry!, out var wanted) || wanted.Count == 0)
            {
                continue;
            }

            if (existingType && context.StateRegistries.TryGetValue(field.ListRegistry!, out var have))
            {
                if (context.Unseen.Contains(field.ListRegistry!))
                {
                    yield return TemplateImportMessages.Reason("dependencyInaccessible", "the dependency is not open for reading");
                    continue;
                }

                var missing = wanted.Where(code => !have.Entries.Any(e => Same(e.Code, code))).Order(StringComparer.Ordinal).ToList();
                if (missing.Count > 0)
                {
                    yield return TemplateImportMessages.Reason(
                        "permitChoiceMissingInBase", $"шаблону потрібні записи {field.ListRegistry}: {string.Join(", ", missing)}, яких немає в базі",
                        ("registry", field.ListRegistry!), ("entries", TemplateImportMessages.List(missing)));
                }

                continue;
            }

            var predicted = context.PackageRegistries.TryGetValue(field.ListRegistry!, out var list)
                ? list.Entries.Where(e => e.IsActive).OrderBy(e => e.Ordinal).ThenBy(e => e.Code, StringComparer.Ordinal)
                    .Select((e, i) => (e.Code, Predicted: TemplateImportPermits.ChoiceCode(i + 1)))
                    .ToList()
                : [];
            var wrong = wanted
                .Where(code => !predicted.Any(p => Same(p.Code, code) && Same(p.Predicted, code)))
                .Order(StringComparer.Ordinal)
                .ToList();
            if (wrong.Count > 0)
            {
                yield return TemplateImportMessages.Reason(
                    "permitChoiceCodeNotReproducible", $"публікація дасть значенням {field.ListRegistry} інші коди, ніж потрібні шаблону: {string.Join(", ", wrong)}",
                    ("registry", field.ListRegistry!), ("entries", TemplateImportMessages.List(wrong)));
            }
        }
    }

    /// <summary>
    /// Група: відсутня — створення з повним складом; наявна — лише ДОДАВАННЯ відсутніх типів у кінець складу. До групи входять
    /// лише опубліковані типи.
    /// </summary>
    private static TemplateImportDependencyDto PermitGroup(
        TemplatePackagePermitGroupDto package, TemplatePackagePermitGroupDto? existing, PermitContext context)
    {
        string[] requiredBy = ["template"];
        var incompatible = new List<string>();
        if (TemplateImportPermits.GroupCodeMismatch(package) is { } mismatch)
        {
            incompatible.Add(mismatch);
        }

        var have = (existing?.Members ?? []).Select(m => m.PermitType).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = package.Members.OrderBy(m => m.Ordinal).Where(m => !have.Contains(m.PermitType)).Select(m => m.PermitType).ToList();
        foreach (var member in added)
        {
            var inPackage = context.PackageTypes.GetValueOrDefault(member);
            var inBase = context.StateTypes.GetValueOrDefault(member);
            if (inPackage is null && inBase is null)
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "permitGroupMemberUnknown", $"типу {member} немає ні в пакеті, ні в базі", ("type", member)));
            }
            else if ((inBase ?? inPackage)!.Status != PermitTypeStatus.Published)
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "permitGroupMemberNotPublished", $"тип {member} не опублікований — до групи входять лише опубліковані", ("type", member)));
            }
        }

        if (existing is null)
        {
            if (context.StateRegistries.ContainsKey(package.Registry))
            {
                incompatible.Add(TemplateImportMessages.Reason(
                    "permitRegistryExists", $"реєстр {package.Registry} уже є, а групи {package.Code} немає", ("registry", package.Registry), ("owner", package.Code)));
            }

            var all = added.Select(m => "member:" + m).ToList();
            return new TemplateImportDependencyDto(
                package.Code, incompatible.Count > 0 ? "incompatible" : "missing", true, requiredBy,
                new TemplateImportAdditionsDto(all.Count, Cap(all)), [], [], 0,
                incompatible.Count > 0 ? string.Join("; ", incompatible) : null);
        }

        if (!Same(package.Registry, existing.Registry))
        {
            incompatible.Add(TemplateImportMessages.Reason(
                "permitRegistryCodeMismatch", $"реєстр групи {existing.Registry} ≠ {package.Registry}",
                ("where", "group"), ("actual", package.Registry), ("expected", existing.Registry)));
        }

        var additions = added.Select(m => "member:" + m).ToList();
        var differences = new List<string>();
        if (!SameJson(package.NameL10n, existing.NameL10n) || !SameJson(package.DescriptionL10n, existing.DescriptionL10n))
        {
            differences.Add("nameL10n");
        }

        if (package.IsActive != existing.IsActive)
        {
            differences.Add($"isActive: {existing.IsActive} ≠ {package.IsActive}");
        }

        var status = incompatible.Count > 0 ? "incompatible" : additions.Count + differences.Count > 0 ? "differs" : "same";

        // ⚠ Шаблон посилається на саму групу; бракуючі типи складу — необов'язкове доповнення.
        return new TemplateImportDependencyDto(
            package.Code, status, true, requiredBy,
            additions.Count > 0 ? new TemplateImportAdditionsDto(additions.Count, Cap(additions)) : null,
            [], Cap(differences), differences.Count,
            incompatible.Count > 0 ? string.Join("; ", incompatible) : null);
    }

    /// <summary>
    /// <c>permitGroupMemberNotAccepted</c>: групу погоджено створити чи доповнити, а відсутній тип її складу — ні; ручний шлях групи
    /// такого типу не знайде.
    /// </summary>
    private static void GroupMembersAccepted(
        List<TemplateImportDependencyDto> permitTypes,
        List<TemplateImportDependencyDto> permitGroups,
        TemplateImportAcceptDto? accept,
        List<TemplateImportIssueDto> blockers)
    {
        var creating = new HashSet<string>(accept?.CreatePermitTypes ?? [], StringComparer.OrdinalIgnoreCase);
        var extending = new HashSet<string>(accept?.ExtendPermitTypes ?? [], StringComparer.OrdinalIgnoreCase);
        var missingTypes = permitTypes.Where(t => t.Status == "missing").Select(t => t.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var group in permitGroups.Where(g => (g.Status == "missing" && creating.Contains(g.Code))
                                                      || (g.Status == "differs" && g.Additions is not null && extending.Contains(g.Code))))
        {
            var notAccepted = (group.Additions?.Items ?? [])
                .Where(i => i.StartsWith("member:", StringComparison.Ordinal))
                .Select(i => i["member:".Length..])
                .Where(code => missingTypes.Contains(code) && !creating.Contains(code))
                .ToList();
            if (notAccepted.Count > 0)
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "permitGroupMemberNotAccepted", "permitGroupMemberNotAccepted", "permitGroup " + group.Code,
                    "Група потребує типів, створення яких не погоджено: " + string.Join(", ", notAccepted),
                    ("code", group.Code), ("types", TemplateImportMessages.List(notAccepted))));
            }
        }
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
                        blockers.Add(TemplateImportMessages.Issue(
                            "dependencyNotAccepted", "dependencyNotAccepted", $"{kind} {dependency.Code}",
                            "Без згоди на створення шаблон не імпортується; потрібен для: " + string.Join(", ", dependency.RequiredBy),
                            ("kind", kind), ("code", dependency.Code), ("requiredBy", TemplateImportMessages.List(dependency.RequiredBy))));
                    }

                    break;

                case "differs" when !extending.Contains(dependency.Code):
                    if (dependency.RequiredAdditions.Count > 0)
                    {
                        blockers.Add(TemplateImportMessages.Issue(
                            "dependencyNotAccepted", "dependencyRequiredAdditions", $"{kind} {dependency.Code}",
                            "Бракує потрібного шаблону (" + string.Join(", ", dependency.RequiredAdditions)
                            + "); без згоди на доповнення шаблон не імпортується. Потрібен для: " + string.Join(", ", dependency.RequiredBy),
                            ("kind", kind), ("code", dependency.Code), ("missing", TemplateImportMessages.List(dependency.RequiredAdditions)),
                            ("requiredBy", TemplateImportMessages.List(dependency.RequiredBy))));
                    }
                    else if (dependency.Additions is not null)
                    {
                        warnings.Add(TemplateImportMessages.Issue(
                            "additionsSkipped", "additionsSkipped", $"{kind} {dependency.Code}",
                            $"Без згоди на доповнення {dependency.Additions.Total.ToString(CultureInfo.InvariantCulture)} елемент(ів) не буде додано; шаблон без них працює.",
                            ("kind", kind), ("code", dependency.Code), ("count", TemplateImportMessages.Num(dependency.Additions.Total))));
                    }

                    break;
            }

            if (dependency.ExistingDifferencesTotal > 0)
            {
                warnings.Add(TemplateImportMessages.Issue(
                    "existingDiffers", "existingDiffers", $"{kind} {dependency.Code}",
                    "Наявне відрізняється від пакета й НЕ змінюється: " + string.Join(", ", dependency.ExistingDifferences),
                    ("kind", kind), ("code", dependency.Code), ("items", TemplateImportMessages.List(dependency.ExistingDifferences)),
                    ("count", TemplateImportMessages.Num(dependency.ExistingDifferencesTotal))));
            }
        }
    }

    // ── Вирази ──────────────────────────────────────────────────────────────────

    private static void CheckExpressions(
        TemplatePackageVersionDto version, TemplatePackageGraph graph, IFormulaEngine formulaEngine, List<TemplateImportIssueDto> blockers)
    {
        var scope = new ExpressionScope(formulaEngine, PublishChecks.Snapshot(graph.Version), TypeContext: null, UnitContext: null)
        {
            OwnFormulas = OwnFormulas(version, graph),
        };
        var ruleScope = scope with { IsRule = true };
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
                    Check(formula.Expression, formula.Dialect, site, scope, $"{sheet.Code}/{table.Code} formula {formula.Scope} {formula.Column ?? formula.RowKey}", blockers);
                }

                foreach (var rule in table.ValidationRules)
                {
                    var site = new ExpressionSite(tableDef.Id, null, ColumnId(rule.Column));
                    Check(rule.Expression, ExpressionDialect.Template, site, ruleScope, $"{sheet.Code}/{table.Code} rule {rule.Code}", blockers);
                }
            }
        }
    }

    /// <summary>The formulas of rows and cells in the package; a column the package does not have is a finding of its own.</summary>
    private static HashSet<(int TableDefId, string RowKey, int? ColumnDefId)> OwnFormulas(
        TemplatePackageVersionDto version, TemplatePackageGraph graph)
    {
        var own = new HashSet<(int TableDefId, string RowKey, int? ColumnDefId)>();
        foreach (var (sheet, table) in version.Sheets.SelectMany(s => s.Tables.Select(t => (s.Code, t))))
        {
            if (!graph.Tables.TryGetValue((sheet, table.Code), out var tableDef))
            {
                continue;
            }

            foreach (var formula in table.Formulas.Where(f => f.Scope != FormulaScope.Column))
            {
                var column = formula.Column is { } code ? graph.Columns.GetValueOrDefault((sheet, table.Code, code)) : null;
                if (formula.RowKey is { } row && (formula.Column is null || column is not null))
                {
                    own.Add((tableDef.Id, row, column?.Id));
                }
            }
        }

        return own;
    }

    private static void Check(
        string expression, ExpressionDialect dialect, ExpressionSite site, ExpressionScope scope, string location,
        List<TemplateImportIssueDto> blockers)
    {
        var diagnostics = new List<ExpressionDiagnostic>();
        if ((expression?.Length ?? 0) > Domain.Entities.Configuration.FormulaDef.MaxExpressionLength)
        {
            blockers.Add(TemplateImportMessages.Issue(
                "expressionInvalid", "expressionTooLong", location, "Вираз довший за межу колонки.",
                ("max", TemplateImportMessages.Num(Domain.Entities.Configuration.FormulaDef.MaxExpressionLength))));
            return;
        }

        PublishChecks.CheckExpression(expression ?? string.Empty, dialect, site, scope, diagnostics);
        if (diagnostics.Count > 0)
        {
            // ⚠ Текст діагностики — від розбірника виразів (інша підсистема), не з каталогу плану: показується як є.
            blockers.Add(TemplateImportMessages.Finding(
                "expressionInvalid", "expressionInvalid", location, $"«{expression}»: {diagnostics[0].Message}", diagnostics[0],
                ("expression", expression ?? string.Empty), ("message", diagnostics[0].Message)));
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
