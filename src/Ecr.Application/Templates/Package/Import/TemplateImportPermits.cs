// src/Ecr.Application/Templates/Package/Import/TemplateImportPermits.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// Типи й групи дозволів у пакеті шаблону — чисті функції, спільні для плану (<see cref="TemplateImportPlanner"/>) і запису
/// (<see cref="TemplateImportPermitWriter"/>): чиї реєстри «належать дозволам», склад чернетки типу з реєстрів пакета і
/// злиття «лише додавання» з наявним складом.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Реєстри типу (шапка <c>PRM_&lt;ТИП&gt;</c>, таблиці <c>PRM_&lt;ТИП&gt;_&lt;ТАБЛИЦЯ&gt;</c>, приховані списки «лише для типу»
/// <c>PRM_&lt;ТИП&gt;_&lt;ТАБЛИЦЯ&gt;_&lt;СТОВПЕЦЬ&gt;</c>) і групи (прихований реєстр групи, <c>PermitGroupErrors.RegistryCode</c>) створює й змінює САМ ручний шлях типу чи групи
/// (публікація типу, створення групи). Тому вони визначаються за власними посиланнями типів і груп пакета, а не за вгадуванням
/// імен, а їхні коди мусять збігатися з тими, що дасть публікація: інакше шаблон посилався б на реєстр, якого не буде.
/// </para>
/// <para>
/// ⛔ Склад типу відновлюється з реєстрів пакета тим самим способом, яким його читає <c>PermitTypeReader</c> з бази: стовпці —
/// поля реєстру таблиці без поля композиції, надбудова — <see cref="TemplatePackagePermitFieldDto"/>, перевірки — активні
/// правила реєстру, значення списку «лише для типу» — активні записи його прихованого реєстру (підпис <c>en</c>, інакше код).
/// </para>
/// </remarks>
public static class TemplateImportPermits
{
    /// <summary>Причина зміни в журналі публікації типу (не коротша за 10 символів).</summary>
    public const string Reason = "Імпорт пакета шаблону";

    /// <summary>
    /// Реєстри пакета, які належать типам і групам дозволів: код реєстру → власник (<c>permitType КОД</c> /
    /// <c>permitGroup КОД</c>). Лише з посилань самих типів і груп пакета.
    /// </summary>
    /// <param name="package">Пакет.</param>
    public static Dictionary<string, string> Ownership(TemplatePackageDto package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in package.Dependencies.PermitTypes)
        {
            foreach (var code in OwnedRegistries(type))
            {
                owned.TryAdd(code, "permitType " + type.Code);
            }
        }

        foreach (var group in package.Dependencies.PermitGroups)
        {
            owned.TryAdd(group.Registry, "permitGroup " + group.Code);
        }

        return owned;
    }

    /// <summary>Реєстри типу за його власними посиланнями: шапка, таблиці, приховані списки «лише для типу».</summary>
    /// <param name="type">Тип пакета.</param>
    public static IEnumerable<string> OwnedRegistries(TemplatePackagePermitTypeDto type)
    {
        ArgumentNullException.ThrowIfNull(type);
        yield return type.HeaderRegistry;
        foreach (var table in type.Tables)
        {
            yield return table.Registry;
        }

        foreach (var field in type.Fields.Where(f => f.ListScope == PermitListScope.TypeOnly && f.ListRegistry is not null))
        {
            yield return field.ListRegistry!;
        }
    }

    /// <summary>
    /// <c>permitRegistryCodeMismatch</c>: коди реєстрів типу, які не збігаються з тими, що дасть публікація
    /// (<see cref="PermitHeaderFields"/>).
    /// </summary>
    /// <param name="type">Тип пакета.</param>
    public static List<string> CodeMismatches(TemplatePackagePermitTypeDto type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var problems = new List<string>();
        void Expect(string actual, string expected, string what, string where)
        {
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(TemplateImportMessages.Reason(
                    "permitRegistryCodeMismatch", $"{what} — реєстр {actual}, публікація типу дасть {expected}",
                    ("where", where), ("actual", actual), ("expected", expected)));
            }
        }

        Expect(type.HeaderRegistry, PermitHeaderFields.HeaderRegistryCode(type.Code), "шапка", "header");
        foreach (var table in type.Tables)
        {
            Expect(table.Registry, PermitHeaderFields.TableRegistryCode(type.Code, table.Code), "таблиця " + table.Code, "table:" + table.Code);
        }

        foreach (var field in type.Fields.Where(f => f.ListScope == PermitListScope.TypeOnly && f.ListRegistry is not null))
        {
            var table = type.Tables.FirstOrDefault(t => string.Equals(t.Registry, field.Registry, StringComparison.OrdinalIgnoreCase));
            if (table is null)
            {
                problems.Add(TemplateImportMessages.Reason(
                    "permitListRegistryNotTable", $"список {field.Field} — реєстр поля {field.Registry} не є таблицею типу",
                    ("field", field.Field), ("registry", field.Registry)));
                continue;
            }

            Expect(field.ListRegistry!, PermitHeaderFields.ListRegistryCode(type.Code, table.Code, field.Field), $"список {table.Code}.{field.Field}", $"list:{table.Code}.{field.Field}");
        }

        return problems;
    }

    /// <summary><c>permitRegistryCodeMismatch</c> для групи: реєстр групи — той, що дасть створення групи.</summary>
    /// <param name="group">Група пакета.</param>
    public static string? GroupCodeMismatch(TemplatePackagePermitGroupDto group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var expected = Permits.Groups.PermitGroupErrors.RegistryCode(group.Code);
        return string.Equals(group.Registry, expected, StringComparison.OrdinalIgnoreCase)
            ? null
            : TemplateImportMessages.Reason(
                "permitRegistryCodeMismatch", $"реєстр групи {group.Registry}, створення групи дасть {expected}",
                ("where", "group"), ("actual", group.Registry), ("expected", expected));
    }

    /// <summary>
    /// Склад типу (у формі чернетки ручного шляху) з реєстрів у формі пакета. Те, чого відновити не можна, — у
    /// <paramref name="problems"/> з кодом причини; такий склад не записується.
    /// </summary>
    /// <param name="type">Тип у формі пакета.</param>
    /// <param name="registries">Реєстри за кодом (пакета чи бази).</param>
    /// <param name="unitId">Id одиниці за кодом каталогу.</param>
    /// <param name="problems">Куди дописати причини.</param>
    public static PermitTypeContent Build(
        TemplatePackagePermitTypeDto type,
        IReadOnlyDictionary<string, TemplatePackageRegistryDto> registries,
        Func<string, int?> unitId,
        List<string> problems)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(registries);
        ArgumentNullException.ThrowIfNull(unitId);
        ArgumentNullException.ThrowIfNull(problems);

        var metas = type.Fields
            .GroupBy(f => (Registry: f.Registry.ToUpperInvariant(), Field: f.Field.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.First());
        var tables = new List<PermitTypeTableDto>();
        foreach (var table in type.Tables.OrderBy(t => t.Ordinal).ThenBy(t => t.Code, StringComparer.Ordinal))
        {
            if (!registries.TryGetValue(table.Registry, out var registry))
            {
                problems.Add(TemplateImportMessages.Reason(
                    "permitRegistryMissing", $"реєстру таблиці {table.Code} ({table.Registry}) немає",
                    ("where", "table:" + table.Code), ("registry", table.Registry)));
                continue;
            }

            var columns = new List<PermitTypeColumnDto>();
            foreach (var field in registry.Fields
                         .Where(f => f.RelationKind != RegistryRelationKind.Composition)
                         .OrderBy(f => f.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal))
            {
                metas.TryGetValue((registry.Code.ToUpperInvariant(), field.Code.ToUpperInvariant()), out var meta);
                IReadOnlyList<string>? choices = null;
                string? listCode = null;
                if (meta?.ListScope == PermitListScope.TypeOnly)
                {
                    if (meta.ListRegistry is null || !registries.TryGetValue(meta.ListRegistry, out var list))
                    {
                        problems.Add(TemplateImportMessages.Reason(
                            "permitRegistryMissing", $"реєстру списку {table.Code}.{field.Code} ({meta.ListRegistry ?? "—"}) немає",
                            ("where", $"list:{table.Code}.{field.Code}"), ("registry", meta.ListRegistry ?? "—")));
                    }
                    else
                    {
                        choices = Choices(list);
                    }
                }
                else if (meta?.ListScope == PermitListScope.SharedRegistry)
                {
                    listCode = meta.ListRegistry;
                }

                int? unit = null;
                if (field.Unit is { } unitCode)
                {
                    unit = unitId(unitCode);
                    if (unit is null)
                    {
                        problems.Add(TemplateImportMessages.Reason(
                            "permitUnitMissing", $"одиниці {unitCode} стовпця {table.Code}.{field.Code} немає",
                            ("unit", unitCode), ("column", $"{table.Code}.{field.Code}")));
                    }
                }

                columns.Add(new PermitTypeColumnDto(
                    field.Code,
                    Copy(field.NameL10n.Values),
                    field.DataType.ToString(),
                    unit,
                    field.IsRequired,
                    field.IsKey,
                    meta?.GroupCode,
                    meta?.Precision,
                    meta?.Scale,
                    meta?.ListScope?.ToString(),
                    listCode,
                    meta?.ListScope == PermitListScope.SamePermitTable ? meta.ListSiblingTableCode : null,
                    choices,
                    field.Ordinal,
                    field.SystemRole));
            }

            tables.Add(new PermitTypeTableDto(table.Code, Copy(table.NameL10n.Values), table.Ordinal, columns, Rules(registry, table.Code, problems), table.SystemRole));
        }

        IReadOnlyList<PermitTypeRuleDto> headerRules = [];
        IReadOnlyList<PermitTypeColumnDto>? headerFields = null;
        if (!registries.TryGetValue(type.HeaderRegistry, out var header))
        {
            problems.Add(TemplateImportMessages.Reason(
                "permitRegistryMissing", $"реєстру шапки {type.HeaderRegistry} немає",
                ("where", "header"), ("registry", type.HeaderRegistry)));
        }
        else
        {
            headerRules = Rules(header, "шапка", problems);
            headerFields = HeaderFields(header, metas, unitId, problems);
        }

        return new PermitTypeContent(Copy(type.NameL10n.Values), PermitTypeCodec.CategoryName(type.Category), tables, headerRules, headerFields);
    }

    /// <summary>Header fields of the package; a package from before the roles gets them by the creation codes, like a type from then.</summary>
    private static IReadOnlyList<PermitTypeColumnDto>? HeaderFields(
        TemplatePackageRegistryDto header, Dictionary<(string Registry, string Field), TemplatePackagePermitFieldDto> metas,
        Func<string, int?> unitId, List<string> problems)
    {
        if (header.Fields.Count == 0)
        {
            return null;
        }

        var fields = new List<PermitTypeColumnDto>();
        foreach (var field in header.Fields.OrderBy(f => f.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal))
        {
            metas.TryGetValue((header.Code.ToUpperInvariant(), field.Code.ToUpperInvariant()), out var meta);
            var unit = field.Unit is { } unitCode ? unitId(unitCode) : null;
            if (field.Unit is not null && unit is null)
            {
                problems.Add(TemplateImportMessages.Reason(
                    "permitUnitMissing", $"unit {field.Unit} of header field {field.Code} is missing", ("unit", field.Unit), ("column", field.Code)));
            }

            fields.Add(new PermitTypeColumnDto(
                field.Code, Copy(field.NameL10n.Values), field.DataType.ToString(), unit, field.IsRequired, field.IsKey,
                meta?.GroupCode, meta?.Precision, meta?.Scale, null, null, null, null, field.Ordinal, field.SystemRole));
        }

        return PermitHeaderFields.WithMissingRoles(fields);
    }

    /// <summary>Header fields: only additions. A role another field holds here, or a field that would join the key, is a difference.</summary>
    private static IReadOnlyList<PermitTypeColumnDto>? MergeHeader(
        IReadOnlyList<PermitTypeColumnDto>? have, IReadOnlyList<PermitTypeColumnDto>? wanted, List<string> additions, List<string> differences)
    {
        if (have is null || wanted is null)
        {
            return have ?? wanted;
        }

        var fields = have.ToList();
        foreach (var field in wanted)
        {
            if (fields.Find(f => string.Equals(f.Code, field.Code, StringComparison.OrdinalIgnoreCase)) is { } current)
            {
                if (!SameColumn(current, field) || !string.Equals(current.SystemRole, field.SystemRole, StringComparison.Ordinal))
                {
                    differences.Add("header:" + field.Code);
                }

                continue;
            }

            var taken = field.SystemRole is not null && fields.Exists(f => f.SystemRole == field.SystemRole);
            if (field.Key || taken)
            {
                differences.Add("header:" + field.Code);
            }

            additions.Add("header:" + field.Code);
            fields.Add(field with
            {
                Key = false,
                Required = field.Required && !field.Key && !taken,
                SystemRole = taken ? null : field.SystemRole,
                Order = fields.Max(f => f.Order) + 1,
            });
        }

        return fields;
    }

    /// <summary>Значення списку «лише для типу»: активні записи його реєстру в порядку, підпис <c>en</c> або код.</summary>
    /// <param name="list">Реєстр списку.</param>
    public static List<string> Choices(TemplatePackageRegistryDto list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return [.. list.Entries
            .Where(e => e.IsActive)
            .OrderBy(e => e.Ordinal).ThenBy(e => e.Code, StringComparer.Ordinal)
            .Select(ChoiceText)];
    }

    /// <summary>Підпис значення списку — як його читає й зіставляє публікація типу.</summary>
    /// <param name="entry">Запис реєстру списку.</param>
    public static string ChoiceText(TemplatePackageRegistryEntryDto entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.DisplayL10n.Get("en") ?? entry.Code;
    }

    /// <summary>
    /// Код, який публікація дасть k-му (від 1) значенню нового списку «лише для типу» (<c>V001</c>, <c>V002</c>, …).
    /// </summary>
    /// <param name="ordinal">Номер значення від 1.</param>
    public static string ChoiceCode(int ordinal)
        => "V" + ordinal.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Неактивні значення й перевірки наявного типу: їх «додавання» знову ввімкнуло б наявне, тож це розбіжність.</summary>
    /// <param name="HeaderRules">Коди неактивних перевірок шапки.</param>
    /// <param name="TableRules">Таблиця → коди неактивних перевірок.</param>
    /// <param name="Choices">«Таблиця/стовпець» → підписи неактивних значень списку.</param>
    public sealed record Inactive(
        IReadOnlySet<string> HeaderRules,
        IReadOnlyDictionary<string, IReadOnlySet<string>> TableRules,
        IReadOnlyDictionary<string, IReadOnlySet<string>> Choices)
    {
        /// <summary>Нічого неактивного.</summary>
        public static Inactive None { get; } = new(
            new HashSet<string>(),
            new Dictionary<string, IReadOnlySet<string>>(),
            new Dictionary<string, IReadOnlySet<string>>());

        /// <summary>Ключ списку в <see cref="Choices"/>.</summary>
        /// <param name="table">Код таблиці.</param>
        /// <param name="column">Код стовпця.</param>
        public static string ListKey(string table, string column) => (table + "/" + column).ToUpperInvariant();
    }

    /// <summary>Неактивне з реєстрів у формі пакета (стан бази для плану).</summary>
    /// <param name="type">Наявний тип у формі пакета.</param>
    /// <param name="registries">Реєстри бази за кодом.</param>
    public static Inactive InactiveOf(TemplatePackagePermitTypeDto type, IReadOnlyDictionary<string, TemplatePackageRegistryDto> registries)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(registries);

        static IReadOnlySet<string> RulesOf(TemplatePackageRegistryDto? registry)
            => (registry?.Rules ?? []).Where(r => !r.IsActive).Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var tableRules = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in type.Tables)
        {
            tableRules[table.Code] = RulesOf(registries.GetValueOrDefault(table.Registry));
        }

        var choices = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in type.Fields.Where(f => f.ListScope == PermitListScope.TypeOnly && f.ListRegistry is not null))
        {
            var table = type.Tables.FirstOrDefault(t => string.Equals(t.Registry, field.Registry, StringComparison.OrdinalIgnoreCase));
            if (table is not null && registries.TryGetValue(field.ListRegistry!, out var list))
            {
                choices[Inactive.ListKey(table.Code, field.Field)] = list.Entries
                    .Where(e => !e.IsActive)
                    .Select(ChoiceText)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        return new Inactive(RulesOf(registries.GetValueOrDefault(type.HeaderRegistry)), tableRules, choices);
    }

    /// <summary>Злиття «лише додавання»: склад, перелік доданого й перелік розбіжностей наявного (не змінюються).</summary>
    /// <param name="Content">Наявний склад + додане.</param>
    /// <param name="Additions">Додане: <c>header:F</c>, <c>table:T</c>, <c>column:T.C</c>, <c>rule:CODE</c>, <c>rule:T.CODE</c>, <c>choice:T.C=підпис</c>.</param>
    /// <param name="Differences">Розбіжності наявного.</param>
    public sealed record Merged(PermitTypeContent Content, List<string> Additions, List<string> Differences);

    /// <summary>
    /// ⛔ Лише ДОДАВАННЯ до наявного складу: відсутні таблиці, стовпці, перевірки й значення списків додаються в кінець;
    /// наявні не змінюються й не прибираються, інша їхня форма в пакеті — лише розбіжність. Неактивні наявні перевірки й
    /// значення не вмикаються знову (теж розбіжність). Назва й категорія — наявні.
    /// </summary>
    /// <param name="existing">Опублікований склад.</param>
    /// <param name="package">Склад із пакета.</param>
    /// <param name="inactive">Неактивне наявного.</param>
    public static Merged Merge(PermitTypeContent existing, PermitTypeContent package, Inactive inactive)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(inactive);

        var additions = new List<string>();
        var differences = new List<string>();
        if (!SameText(existing.NameL10n, package.NameL10n))
        {
            differences.Add("nameL10n");
        }

        var tables = existing.Tables.ToList();
        foreach (var wanted in package.Tables)
        {
            var index = tables.FindIndex(t => string.Equals(t.Code, wanted.Code, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                additions.Add("table:" + wanted.Code);
                additions.AddRange(wanted.Columns.Select(c => $"column:{wanted.Code}.{c.Code}"));
                additions.AddRange(wanted.Rules.Select(r => $"rule:{wanted.Code}.{r.Code}"));
                tables.Add(wanted with { Order = tables.Count == 0 ? 1 : tables.Max(t => t.Order) + 1 });
                continue;
            }

            var have = tables[index];
            if (!SameText(have.NameL10n, wanted.NameL10n))
            {
                differences.Add("table:" + wanted.Code);
            }

            var columns = have.Columns.ToList();
            foreach (var column in wanted.Columns)
            {
                var at = columns.FindIndex(c => string.Equals(c.Code, column.Code, StringComparison.OrdinalIgnoreCase));
                if (at < 0)
                {
                    additions.Add($"column:{wanted.Code}.{column.Code}");
                    columns.Add(column with { Order = columns.Count == 0 ? 1 : columns.Max(c => c.Order) + 1 });
                    continue;
                }

                var current = columns[at];
                if (!SameColumn(current, column))
                {
                    differences.Add($"column:{wanted.Code}.{column.Code}");
                }

                if (current.ListScope == nameof(PermitListScope.TypeOnly)
                    && column.ListScope == nameof(PermitListScope.TypeOnly)
                    && column.Choices is { Count: > 0 } choices)
                {
                    var known = new HashSet<string>(current.Choices ?? [], StringComparer.OrdinalIgnoreCase);
                    var off = inactive.Choices.GetValueOrDefault(Inactive.ListKey(wanted.Code, column.Code))
                              ?? new HashSet<string>();
                    var added = new List<string>();
                    foreach (var choice in choices.Where(c => !known.Contains(c)))
                    {
                        if (off.Contains(choice))
                        {
                            differences.Add($"choice:{wanted.Code}.{column.Code}={choice} (inactive)");
                        }
                        else
                        {
                            additions.Add($"choice:{wanted.Code}.{column.Code}={choice}");
                            added.Add(choice);
                        }
                    }

                    if (added.Count > 0)
                    {
                        columns[at] = current with { Choices = [.. current.Choices ?? [], .. added] };
                    }
                }
            }

            var rules = MergeRules(
                have.Rules, wanted.Rules, inactive.TableRules.GetValueOrDefault(wanted.Code) ?? new HashSet<string>(), wanted.Code + ".",
                additions, differences);
            tables[index] = have with { Columns = columns, Rules = rules };
        }

        var headerRules = MergeRules(existing.Rules, package.Rules, inactive.HeaderRules, string.Empty, additions, differences);
        var headerFields = MergeHeader(existing.HeaderFields, package.HeaderFields, additions, differences);
        return new Merged(existing with { Tables = tables, Rules = headerRules, HeaderFields = headerFields }, additions, differences);
    }

    /// <summary>
    /// Перевірки ручного шляху (заміна чернетки й публікація) над складом БЕЗ запису: <c>null</c> — склад пройде, інакше причина
    /// <c>permitDefinitionInvalid</c> з ключем повідомлення.
    /// </summary>
    /// <param name="typeCode">Код типу.</param>
    /// <param name="content">Склад.</param>
    /// <param name="published">Опублікований склад; <c>null</c> — новий тип.</param>
    public static string? Check(string typeCode, PermitTypeContent content, PermitTypeContent? published)
    {
        try
        {
            var normalized = PermitTypeAssembler.Normalize(content);
            PermitTypeDefinitionValidator.Validate(typeCode, normalized, published is null ? null : PermitTypeAssembler.Normalize(published));
            PermitTypeDefinitionValidator.ValidateForPublish(normalized);
            return PermitTypeCodec.IsOversized(PermitTypeCodec.Serialize(normalized))
                ? TemplateImportMessages.Reason("permitDefinitionInvalid", "чернетка типу більша за межу", ("message", string.Empty), ("key", "oversized"))
                : null;
        }
        catch (BusinessRuleException ex)
        {
            var key = ex.Details?.GetValueOrDefault("messageKey") as string;
            // ⚠ `message` — текст валідатора ручного шляху (інша підсистема); `key` — його ключ каталогу, якщо є.
            return TemplateImportMessages.Reason(
                "permitDefinitionInvalid", $"{ex.Message}" + (key is null ? string.Empty : $" ({key})"),
                ("message", ex.Message), ("key", key ?? string.Empty));
        }
    }

    private static List<PermitTypeRuleDto> MergeRules(
        IReadOnlyList<PermitTypeRuleDto> have,
        IReadOnlyList<PermitTypeRuleDto> wanted,
        IReadOnlySet<string> inactive,
        string prefix,
        List<string> additions,
        List<string> differences)
    {
        var rules = have.ToList();
        foreach (var rule in wanted)
        {
            var current = rules.FirstOrDefault(r => string.Equals(r.Code, rule.Code, StringComparison.OrdinalIgnoreCase));
            if (current is not null)
            {
                if (!string.Equals(current.Expression, rule.Expression, StringComparison.Ordinal)
                    || !string.Equals(current.Severity, rule.Severity, StringComparison.Ordinal)
                    || !SameText(current.NameL10n, rule.NameL10n))
                {
                    differences.Add($"rule:{prefix}{rule.Code}");
                }
            }
            else if (inactive.Contains(rule.Code))
            {
                differences.Add($"rule:{prefix}{rule.Code} (inactive)");
            }
            else
            {
                additions.Add($"rule:{prefix}{rule.Code}");
                rules.Add(rule);
            }
        }

        return rules;
    }

    private static List<PermitTypeRuleDto> Rules(TemplatePackageRegistryDto registry, string where, List<string> problems)
    {
        var rules = new List<PermitTypeRuleDto>();
        foreach (var rule in (registry.Rules ?? []).Where(r => r.IsActive).OrderBy(r => r.Code, StringComparer.Ordinal))
        {
            // Публікація типу пише лише вирази; правило іншого виду ручний шлях типу не виразить.
            if (rule.RuleKind != RegistryRuleKind.Expression)
            {
                problems.Add(TemplateImportMessages.Reason(
                    "permitRuleKindUnsupported", $"перевірка {rule.Code} ({where}) виду {rule.RuleKind}",
                    ("rule", rule.Code), ("where", where == "шапка" ? "header" : "table:" + where), ("kind", rule.RuleKind.ToString())));
                continue;
            }

            rules.Add(new PermitTypeRuleDto(
                rule.Code,
                Copy(rule.MessageL10n.Values),
                rule.Expression,
                rule.Severity == ValidationSeverity.Error ? "Block" : "Warn"));
        }

        return rules;
    }

    private static bool SameColumn(PermitTypeColumnDto a, PermitTypeColumnDto b)
        => string.Equals(a.DataType, b.DataType, StringComparison.Ordinal)
           && (a.Required || a.Key) == (b.Required || b.Key)
           && a.Key == b.Key
           && string.Equals(a.Group, b.Group, StringComparison.OrdinalIgnoreCase)
           && a.Precision == b.Precision
           && a.Scale == b.Scale
           && string.Equals(a.ListScope, b.ListScope, StringComparison.Ordinal)
           && (a.ListScope == nameof(PermitListScope.TypeOnly)
               || string.Equals(a.ListRegistryCode, b.ListRegistryCode, StringComparison.OrdinalIgnoreCase))
           && string.Equals(a.SiblingTableCode, b.SiblingTableCode, StringComparison.OrdinalIgnoreCase)
           && a.UnitId == b.UnitId
           && SameText(a.NameL10n, b.NameL10n);

    private static bool SameText(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count
           && a.All(p => b.TryGetValue(p.Key, out var other) && string.Equals(p.Value, other, StringComparison.Ordinal));

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> values)
        => new(values, StringComparer.OrdinalIgnoreCase);
}
