// src/Ecr.Application/Templates/Package/TemplatePackageMapper.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;

namespace Ecr.Application.Templates.Package;

/// <summary>
/// Перетворює сирий граф версії (<see cref="TemplatePackageSource"/>) на пакет <c>ecr-template-package</c> v1 без
/// жодного Id бази: усі посилання — кодами.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Що саме переноситься з кожної сутності, а що ні й чому — <see cref="TemplatePackageFieldMap"/>; сторож
/// <c>TemplatePackageFieldMapTests</c> звіряє його з моделлю EF, тож нове поле сутності не загубиться мовчки.
/// Змінюючи цей файл, змінюйте й мапу.
/// </para>
/// <para>
/// ⚠ М'яко видалене (<c>IsDeleted</c>) не вивантажується. Посилання, яке не вдається назвати кодом (ціль видалена чи
/// поза версією), не вигадується: елемент, що без нього не має сенсу (формула без цілі), пропускається, а в
/// <see cref="TemplatePackageDto.Warnings"/> пишеться, що саме й чому.
/// </para>
/// <para>
/// ⚠ Порядок у пакеті детермінований (за порядковим номером, далі кодом): той самий граф дає той самий текст, а отже
/// й ту саму SHA-256 у журналі безпеки.
/// </para>
/// </remarks>
public static class TemplatePackageMapper
{
    /// <summary>Значення поля <c>format</c>.</summary>
    public const string Format = "ecr-template-package";

    /// <summary>Версія формату.</summary>
    public const int FormatVersion = 1;

    /// <summary>Чому в довідника немає записів: його записи — самі дозволи (рішення 12 людини).</summary>
    public const string PermitDataOmitted = "permitData";

    /// <summary>Будує пакет.</summary>
    /// <param name="source">Граф версії з залежностями.</param>
    /// <param name="exportedAt">Момент експорту, UTC.</param>
    /// <param name="productVersion">Версія продукту; <c>null</c> — невідома.</param>
    /// <returns>Пакет без Id бази.</returns>
    public static TemplatePackageDto Map(TemplatePackageSource source, DateTime exportedAt, string? productVersion)
    {
        ArgumentNullException.ThrowIfNull(source);

        var context = new MapContext(source);
        var version = source.Version;

        var sheets = version.Sheets
            .Where(s => !s.IsDeleted)
            .OrderBy(s => s.Ordinal).ThenBy(s => s.Code, StringComparer.Ordinal)
            .Select(context.Sheet)
            .ToList();

        var versionDto = new TemplatePackageVersionDto(
            version.Version,
            version.Layout,
            version.WorkflowMode,
            [.. source.Styles.OrderBy(s => s.Code, StringComparer.Ordinal).Select(Style)],
            [.. version.HeaderFields
                .Where(f => !f.IsDeleted)
                .OrderBy(f => f.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal)
                .Select(f => new TemplatePackageHeaderFieldDto(
                    f.Code, f.LabelL10n, f.Ordinal, f.DataType, f.IsRequired,
                    context.Registry(f.LookupRegistryDefId, $"поле шапки {f.Code}"), f.SystemRole))],
            [.. source.SheetGroupRules
                .OrderBy(r => r.SheetGroup, StringComparer.Ordinal)
                .ThenBy(r => r.RuleKind)
                .ThenBy(r => r.TargetGroup, StringComparer.Ordinal)
                .Select(r => new TemplatePackageSheetGroupRuleDto(r.SheetGroup, r.RuleKind, r.TargetGroup))],
            [.. source.ConditionalFormats
                .OrderBy(r => r.Ordinal).ThenBy(r => r.ColumnCode, StringComparer.Ordinal)
                .Select(r => new TemplatePackageConditionalFormatDto(
                    r.ColumnCode, r.Ordinal, r.Operator, r.Value, r.ValueTo, r.BackgroundHex, r.ForegroundHex, r.IsBold,
                    r.Scope, r.TableCode, r.RowKeys is null ? null : [.. r.RowKeys], r.RefColumnCode, r.Pattern))],
            sheets,
            context.Relations(),
            context.CalculationBindings());

        var template = source.Template;
        var templateDto = new TemplatePackageTemplateDto(
            template.Code,
            template.NameL10n,
            context.Tags(template.TagsJson),
            template.SingleDocumentPerProject,
            template.YearEditWindow,
            template.MaxDocumentsPerProject);

        // Залежності — ПІСЛЯ версії: одиниці збираються з колонок версії й полів довідників.
        var registries = source.Registries
            .OrderBy(r => r.Definition.Code, StringComparer.Ordinal)
            .Select(context.RegistryDto)
            .ToList();

        var dependencies = new TemplatePackageDependenciesDto(
            context.UsedUnits(),
            // ⚠ Методології прив'язок — у переліку завжди (D-588): імпорт блокує відсутню ще до прив'язок.
            [.. source.MethodologyCodes
                .Concat((source.CalculationBindings ?? []).Select(b => b.MethodologyCode))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(code => new TemplatePackageMethodologyRefDto(code))],
            registries,
            [.. source.PermitTypes.OrderBy(p => p.Definition.Code, StringComparer.Ordinal).Select(context.PermitType)],
            [.. source.PermitGroups.OrderBy(g => g.Code, StringComparer.Ordinal).Select(context.PermitGroup)]);

        return new TemplatePackageDto(
            Format,
            FormatVersion,
            DateTime.SpecifyKind(exportedAt, DateTimeKind.Utc),
            new TemplatePackageOriginDto(productVersion),
            templateDto,
            versionDto,
            dependencies,
            context.Warnings);
    }

    /// <summary>
    /// Лише залежності — тим самим перетворенням, що й у пакеті: імпорт порівнює наявні в базі довідники й типи дозволів
    /// із пакетом у ТІЙ САМІЙ формі (за кодами), тож розбіжність формату між експортом і порівнянням неможлива.
    /// </summary>
    /// <param name="registries">Довідники (без замикання — які дали).</param>
    /// <param name="permitTypes">Типи дозволів.</param>
    /// <param name="permitGroups">Групи типів дозволів.</param>
    /// <param name="units">Каталог одиниць.</param>
    /// <param name="entryKeys">Коди записів поза вивантаженими.</param>
    /// <returns>Залежності й попередження перетворення.</returns>
    public static (TemplatePackageDependenciesDto Dependencies, IReadOnlyList<string> Warnings) MapDependencies(
        IReadOnlyList<TemplatePackageRegistrySource> registries,
        IReadOnlyList<TemplatePackagePermitTypeSource> permitTypes,
        IReadOnlyList<PermitGroup> permitGroups,
        IReadOnlyDictionary<int, TemplatePackageUnitSource> units,
        IReadOnlyDictionary<long, TemplatePackageEntryKey> entryKeys)
    {
        // ⚠ Порожня версія-заглушка: контекст перетворення будує словники ідентичностей версії, а тут версії немає.
        var placeholder = new TemplatePackageSource(
            new Template(Ecr.Domain.ValueObjects.EcrCode.Create("DEPENDENCIES"), new Ecr.Domain.ValueObjects.LocalizedText(), 0, DateTime.UnixEpoch),
            new TemplateVersion(0, "0", 0, DateTime.UnixEpoch),
            [], [], [], [], [], [], units, registries, entryKeys, permitTypes, permitGroups);
        var context = new MapContext(placeholder);

        var dependencies = new TemplatePackageDependenciesDto(
            [],
            [],
            [.. registries.OrderBy(r => r.Definition.Code, StringComparer.Ordinal).Select(context.RegistryDto)],
            [.. permitTypes.OrderBy(p => p.Definition.Code, StringComparer.Ordinal).Select(context.PermitType)],
            [.. permitGroups.OrderBy(g => g.Code, StringComparer.Ordinal).Select(context.PermitGroup)]);
        return (dependencies, context.Warnings);
    }

    private static TemplatePackageStyleDto Style(StyleDef s)
        => new(
            s.Code, s.FontName, Number(s.FontSize), s.IsBold, s.IsItalic, s.ForegroundArgb, s.BackgroundArgb,
            s.BorderJson, s.HorizontalAlign, s.VerticalAlign, s.WrapText, s.NumberFormat);

    // ⛔ D-30: decimal — рядком в інваріантній культурі, без втрати знаків.
    private static string? Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);

    /// <summary>Стан одного перетворення: словники «Id → код» і попередження.</summary>
    private sealed class MapContext
    {
        private readonly TemplatePackageSource _source;
        private readonly List<string> _warnings = [];
        private readonly Dictionary<int, string> _registryCodes = [];
        private readonly Dictionary<long, TemplatePackageEntryKey> _entries = [];
        private readonly Dictionary<int, string> _styleCodes;
        private readonly Dictionary<int, TemplatePackageColumnRefDto> _columns = [];
        private readonly Dictionary<int, TemplatePackageTableRefDto> _tables = [];
        private readonly Dictionary<int, (TemplatePackageTableRefDto Table, string RowKey)> _rows = [];
        private readonly Dictionary<int, (string Registry, string Field)> _registryFields = [];
        private readonly Dictionary<int, string> _permitTypeCodes;
        private readonly HashSet<int> _usedUnits = [];
        private readonly ILookup<int, MonthInputAlias> _aliases;

        public MapContext(TemplatePackageSource source)
        {
            _source = source;
            _styleCodes = source.Styles.ToDictionary(s => s.Id, s => s.Code);
            _permitTypeCodes = source.PermitTypes.ToDictionary(p => p.Definition.Id, p => p.Definition.Code);
            _aliases = source.MonthInputAliases.ToLookup(a => a.TableDefId);

            foreach (var (id, key) in source.EntryKeys)
            {
                _entries[id] = key;
            }

            foreach (var registry in source.Registries)
            {
                _registryCodes[registry.Definition.Id] = registry.Definition.Code;
                foreach (var entry in registry.Entries)
                {
                    _entries[entry.Id] = new TemplatePackageEntryKey(registry.Definition.Code, entry.Code);
                }

                foreach (var field in registry.Fields)
                {
                    _registryFields[field.Id] = (registry.Definition.Code, field.Code);
                }
            }

            // Ідентичності ЖИВИХ аркушів, таблиць, колонок і рядків: посилання на видалене не має коду в пакеті.
            foreach (var sheet in source.Version.Sheets.Where(s => !s.IsDeleted))
            {
                foreach (var table in sheet.Tables.Where(t => !t.IsDeleted))
                {
                    var tableRef = new TemplatePackageTableRefDto(sheet.Code, table.Code);
                    _tables[table.Id] = tableRef;
                    foreach (var column in table.Columns.Where(c => !c.IsDeleted))
                    {
                        _columns[column.Id] = new TemplatePackageColumnRefDto(sheet.Code, table.Code, column.Code);
                    }

                    foreach (var row in table.Rows.Where(r => !r.IsDeleted))
                    {
                        _rows[row.Id] = (tableRef, row.RowKeyValue);
                    }
                }
            }
        }

        public IReadOnlyList<string> Warnings => _warnings;

        public IReadOnlyList<string> Tags(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<string>>(json) is { } tags
                    ? [.. tags.Where(t => !string.IsNullOrWhiteSpace(t))]
                    : [];
            }
            catch (JsonException)
            {
                _warnings.Add($"Теги шаблону не є JSON-масивом рядків і не вивантажені: {json}");
                return [];
            }
        }

        public string? Registry(int? id, string owner)
        {
            if (id is not { } registryId)
            {
                return null;
            }

            if (_registryCodes.TryGetValue(registryId, out var code))
            {
                return code;
            }

            _warnings.Add($"{owner}: довідник {registryId.ToString(CultureInfo.InvariantCulture)} не знайдено — посилання не вивантажено.");
            return null;
        }

        public string? Unit(int? id, string owner)
        {
            if (id is not { } unitId)
            {
                return null;
            }

            if (_source.Units.TryGetValue(unitId, out var unit))
            {
                _usedUnits.Add(unitId);
                return unit.Code;
            }

            _warnings.Add($"{owner}: одиниці {unitId.ToString(CultureInfo.InvariantCulture)} немає в каталозі — посилання не вивантажено.");
            return null;
        }

        public IReadOnlyList<TemplatePackageUnitRefDto> UsedUnits()
            => [.. _usedUnits
                .Select(id => _source.Units[id])
                .OrderBy(u => u.Code, StringComparer.Ordinal)
                .Select(u => new TemplatePackageUnitRefDto(u.Code, u.SymbolL10n))];

        private string? StyleCode(int? id, string owner)
        {
            if (id is not { } styleId)
            {
                return null;
            }

            if (_styleCodes.TryGetValue(styleId, out var code))
            {
                return code;
            }

            _warnings.Add($"{owner}: стилю {styleId.ToString(CultureInfo.InvariantCulture)} немає у версії — посилання не вивантажено.");
            return null;
        }

        private TemplatePackageEntryRefDto? Entry(long id, string owner)
        {
            if (_entries.TryGetValue(id, out var key))
            {
                return new TemplatePackageEntryRefDto(key.Registry, key.Entry);
            }

            _warnings.Add($"{owner}: запису довідника {id.ToString(CultureInfo.InvariantCulture)} не знайдено — посилання не вивантажено.");
            return null;
        }

        public TemplatePackageSheetDto Sheet(SheetDef sheet)
            => new(
                sheet.Code,
                sheet.NameL10n,
                sheet.Ordinal,
                sheet.SheetGroup,
                sheet.IsMandatory,
                sheet.IsCopyable,
                sheet.IsVisible,
                [.. sheet.Tables
                    .Where(t => !t.IsDeleted)
                    .OrderBy(t => t.Ordinal).ThenBy(t => t.Code, StringComparer.Ordinal)
                    .Select(t => Table(sheet, t))]);

        private TemplatePackageTableDto Table(SheetDef sheet, TableDef table)
        {
            var where = $"таблиця {sheet.Code}/{table.Code}";
            var groupCodes = table.HeaderGroups.ToDictionary(g => g.Id, g => g.Code);
            var columns = table.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Id, c => c.Code);
            var rows = table.Rows.Where(r => !r.IsDeleted).ToDictionary(r => r.Id, r => r.RowKeyValue);

            return new TemplatePackageTableDto(
                table.Code,
                table.NameL10n,
                table.Ordinal,
                table.LayoutKind,
                table.RowMode,
                table.MaxDynamicRows,
                StyleCode(table.HeaderStyleId, where),
                table.StorageMode,
                [.. table.HeaderGroups
                    .OrderBy(g => g.Ordinal).ThenBy(g => g.Code, StringComparer.Ordinal)
                    .Select(g => new TemplatePackageHeaderGroupDto(
                        g.Code,
                        g.ParentGroupId is { } parent && groupCodes.TryGetValue(parent, out var parentCode) ? parentCode : null,
                        g.Ordinal,
                        g.HeaderL10n))],
                [.. table.Columns
                    .Where(c => !c.IsDeleted)
                    .OrderBy(c => c.Ordinal).ThenBy(c => c.Code, StringComparer.Ordinal)
                    .Select(c => Column(where, c, groupCodes))],
                [.. table.Rows
                    .Where(r => !r.IsDeleted)
                    .OrderBy(r => r.Ordinal).ThenBy(r => r.RowKeyValue, StringComparer.Ordinal)
                    .Select(r => Row(where, r, rows))],
                Formulas(where, table, columns, rows),
                ValidationRules(where, table, columns),
                MonthInputAliases(where, table, columns),
                RowExclusion(where, table, columns),
                // Always written: a package without it is from an older build (TemplatePackageFormerReaderRules).
                table.ZeroInputMonthGivesZeroResults);
        }

        private TemplatePackageColumnDto Column(string where, ColumnDef c, Dictionary<int, string> groupCodes)
        {
            var owner = $"{where}, колонка {c.Code}";
            string? group = null;
            if (c.HeaderGroupId is { } groupId && !groupCodes.TryGetValue(groupId, out group))
            {
                _warnings.Add($"{owner}: групи заголовків {groupId.ToString(CultureInfo.InvariantCulture)} немає в таблиці — посилання не вивантажено.");
            }

            TemplatePackageColumnRefDto? cascade = null;
            if (c.CascadeFromColumnId is { } cascadeId && !_columns.TryGetValue(cascadeId, out cascade))
            {
                _warnings.Add($"{owner}: колонки-джерела каскаду {cascadeId.ToString(CultureInfo.InvariantCulture)} немає серед живих колонок версії — каскад не вивантажено.");
            }

            return new TemplatePackageColumnDto(
                c.Code,
                c.HeaderL10n,
                c.Ordinal,
                c.DataType,
                c.Precision,
                c.Scale,
                c.IsReadOnly,
                c.IsRequired,
                c.IsHidden,
                c.WidthPx,
                group,
                c.IsMonthColumn,
                c.MonthNumber,
                c.DefaultValue,
                c.DisplayFormat,
                Registry(c.LookupRegistryDefId, owner),
                c.LookupFilter,
                cascade,
                Unit(c.UnitId, owner),
                c.IsBusinessKey,
                c.IsScopeField,
                c.IsIndexed,
                StyleCode(c.StyleId, owner),
                c.ShowsTotal ? null : false);
        }

        private TemplatePackageRowDto Row(string where, RowDef r, Dictionary<int, string> rows)
        {
            var owner = $"{where}, рядок {r.RowKeyValue}";
            string? parent = null;
            if (r.ParentRowDefId is { } parentId && !rows.TryGetValue(parentId, out parent))
            {
                _warnings.Add($"{owner}: батьківського рядка {parentId.ToString(CultureInfo.InvariantCulture)} немає серед живих рядків таблиці — посилання не вивантажено.");
            }

            var defaults = r.CellDefaults;

            return new TemplatePackageRowDto(
                r.RowKeyValue,
                r.Ordinal,
                r.LabelL10n,
                r.RowKind,
                parent,
                r.IsReadOnly,
                StyleCode(r.StyleId, owner),
                defaults.Count == 0
                    ? null
                    : new SortedDictionary<string, string>(defaults.ToDictionary(), StringComparer.Ordinal),
                r.ExportName,
                r.ExportAliases.Count == 0
                    ? null
                    : new SortedDictionary<string, int>(r.ExportAliases.ToDictionary(), StringComparer.Ordinal),
                r.CalculationRole == Domain.Enums.RowCalculationRole.None ? null : r.CalculationRole,
                r.CalculationTarget,
                r.MonthNumber,
                Unit(r.UnitId, owner));
        }

        private List<TemplatePackageFormulaDto> Formulas(
            string where, TableDef table, Dictionary<int, string> columns, Dictionary<int, string> rows)
        {
            var result = new List<TemplatePackageFormulaDto>();
            foreach (var f in table.Formulas.Where(f => !f.IsDeleted))
            {
                string? column = null;
                string? rowKey = null;
                if ((f.ColumnDefId is { } columnId && !columns.TryGetValue(columnId, out column))
                    || (f.RowDefId is { } rowId && !rows.TryGetValue(rowId, out rowKey)))
                {
                    // ⛔ Формула без цілі в пакеті — це або CK_Formula_Scope на імпорті, або формула не на тій комірці.
                    _warnings.Add($"{where}: формула {f.Scope} «{f.Expression}» посилається на видалену чи чужу колонку/рядок — не вивантажена.");
                    continue;
                }

                result.Add(new TemplatePackageFormulaDto(
                    f.Scope, column, rowKey, f.Dialect, f.Expression, f.IsCrossSheet, f.IsSnapshot, f.AllowManualOverride));
            }

            return [.. result
                .OrderBy(x => x.Scope)
                .ThenBy(x => x.Column, StringComparer.Ordinal)
                .ThenBy(x => x.RowKey, StringComparer.Ordinal)
                .ThenBy(x => x.Expression, StringComparer.Ordinal)];
        }

        private List<TemplatePackageValidationRuleDto> ValidationRules(
            string where, TableDef table, Dictionary<int, string> columns)
        {
            var result = new List<TemplatePackageValidationRuleDto>();
            foreach (var rule in table.ValidationRules.OrderBy(r => r.Code, StringComparer.Ordinal))
            {
                string? column = null;
                if (rule.ColumnDefId is { } columnId && !columns.TryGetValue(columnId, out column))
                {
                    // ⛔ Як і клон (A1-03): правило колонки без колонки стало б правилом на ВСЮ таблицю.
                    _warnings.Add($"{where}: правило валідації {rule.Code} посилається на колонку поза живими колонками таблиці — не вивантажене.");
                    continue;
                }

                result.Add(new TemplatePackageValidationRuleDto(
                    rule.Code, rule.Severity, rule.Scope, column, rule.Expression, rule.MessageL10n, rule.IsActive));
            }

            return result;
        }

        private List<TemplatePackageMonthInputAliasDto> MonthInputAliases(
            string where, TableDef table, Dictionary<int, string> columns)
        {
            var result = new List<TemplatePackageMonthInputAliasDto>();
            foreach (var alias in _aliases[table.Id]
                         .OrderBy(a => a.Alias, StringComparer.Ordinal).ThenBy(a => a.MonthNumber))
            {
                if (!columns.TryGetValue(alias.ColumnDefId, out var column))
                {
                    _warnings.Add($"{where}: псевдонім {alias.Alias} (місяць {alias.MonthNumber.ToString(CultureInfo.InvariantCulture)}) посилається на видалену колонку — не вивантажений.");
                    continue;
                }

                result.Add(new TemplatePackageMonthInputAliasDto(alias.Alias, alias.MonthNumber, column));
            }

            return result;
        }

        private TemplatePackageRowExclusionDto? RowExclusion(
            string where, TableDef table, Dictionary<int, string> columns)
        {
            if (table.RowExclusion is not { } rule)
            {
                if (!string.IsNullOrWhiteSpace(table.RowExclusionJson))
                {
                    _warnings.Add($"{where}: правило «рядок не рахується» не розбирається — не вивантажене.");
                }

                return null;
            }

            if (!columns.ContainsValue(rule.StatusColumnCode))
            {
                _warnings.Add($"{where}: колонки статусу {rule.StatusColumnCode} правила «рядок не рахується» немає серед живих колонок.");
            }

            var counted = rule.CountedEntryIds
                .Distinct()
                .Select(id => Entry(id, $"{where}, правило «рядок не рахується»"))
                .OfType<TemplatePackageEntryRefDto>()
                .OrderBy(e => e.Registry, StringComparer.Ordinal).ThenBy(e => e.Entry, StringComparer.Ordinal)
                .ToList();

            return new TemplatePackageRowExclusionDto(
                rule.StatusColumnCode, counted, rule.EmptyIsExcluded, rule.StatusRequired);
        }

        public List<TemplatePackageRelationDto> Relations()
        {
            var result = new List<TemplatePackageRelationDto>();
            foreach (var r in _source.Relations.OrderBy(r => r.Code, StringComparer.Ordinal))
            {
                if (!_tables.TryGetValue(r.SourceTableDefId, out var sourceTable)
                    || !_tables.TryGetValue(r.TargetTableDefId, out var targetTable))
                {
                    _warnings.Add($"Зв'язок {r.Code}: таблиця-джерело чи приймач поза живими таблицями версії — не вивантажений.");
                    continue;
                }

                result.Add(new TemplatePackageRelationDto(
                    r.Code, sourceTable, targetTable, r.RelationKind, r.MatchJson, r.MapJson, r.OnSourceChange, r.IsActive));
            }

            return result;
        }

        /// <summary>
        /// Прив'язки розрахунку колонок версії (D-588) — усі, активні й вимкнені, за адресою колонки, методології й виходу.
        /// </summary>
        /// <remarks>
        /// ⛔ Fail-closed: прив'язка, чия колонка не жива колонка версії, чий предикат не плаский JSON-об'єкт чи чий ключ
        /// предиката не розв'язується у шлях колонки ЦІЄЇ версії, не вивантажується — попередження називає місце. Ні
        /// прибрати ключ (розширило б прив'язку на всі рядки), ні вивантажити Id бази не можна.
        /// </remarks>
        public List<TemplatePackageCalculationBindingDto> CalculationBindings()
        {
            var result = new List<TemplatePackageCalculationBindingDto>();
            foreach (var source in _source.CalculationBindings ?? [])
            {
                var binding = source.Binding;
                var what = $"{source.MethodologyCode}.{binding.OutputCode}";
                if (!_columns.TryGetValue(binding.ColumnDefId, out var column))
                {
                    _warnings.Add($"Прив'язка розрахунку {what}: колонки {binding.ColumnDefId.ToString(CultureInfo.InvariantCulture)} немає серед живих колонок версії — не вивантажена.");
                    continue;
                }

                var owner = $"Прив'язка розрахунку {TemplatePackageBindingMatch.Path(column)} ← {what}";
                if (!Calculations.CalculationBindingRules.IsFlatObject(binding.MatchJson))
                {
                    _warnings.Add($"{owner}: предикат не є пласким JSON-об'єктом (не збігається з жодним рядком) — не вивантажена.");
                    continue;
                }

                var match = TemplatePackageBindingMatch.ToPackage(
                    binding.MatchJson,
                    id => _columns.TryGetValue(id, out var keyColumn) ? TemplatePackageBindingMatch.Path(keyColumn) : null,
                    out var unresolved);
                if (match is null)
                {
                    _warnings.Add($"{owner}: ключ предиката «{unresolved}» не є колонкою цієї версії — не вивантажена.");
                    continue;
                }

                result.Add(new TemplatePackageCalculationBindingDto(
                    column, source.MethodologyCode, binding.OutputCode, binding.IsActive, match));
            }

            return [.. result
                .OrderBy(b => b.Column.Sheet, StringComparer.Ordinal)
                .ThenBy(b => b.Column.Table, StringComparer.Ordinal)
                .ThenBy(b => b.Column.Column, StringComparer.Ordinal)
                .ThenBy(b => b.Methodology, StringComparer.Ordinal)
                .ThenBy(b => b.Output, StringComparer.Ordinal)
                .ThenBy(b => b.Match, StringComparer.Ordinal)];
        }

        public TemplatePackageRegistryDto RegistryDto(TemplatePackageRegistrySource registry)
        {
            var def = registry.Definition;
            var owner = $"довідник {def.Code}";
            var levelCodes = registry.Levels.ToDictionary(l => l.Id, l => l.Code);
            var fieldCodes = registry.Fields.ToDictionary(f => f.Id, f => f.Code);
            var keyFields = registry.KeyFields.ToLookup(k => k.RegistryKeyDefId);
            var values = registry.Values.ToLookup(v => v.RegistryEntryId);

            string? Level(int? id, string what)
            {
                if (id is not { } levelId)
                {
                    return null;
                }

                if (levelCodes.TryGetValue(levelId, out var code))
                {
                    return code;
                }

                _warnings.Add($"{what}: рівня {levelId.ToString(CultureInfo.InvariantCulture)} немає в довіднику — посилання не вивантажено.");
                return null;
            }

            var fields = registry.Fields
                .OrderBy(f => f.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal)
                .Select(f => new TemplatePackageRegistryFieldDto(
                    f.Code,
                    f.NameL10n,
                    f.DataType,
                    f.Ordinal,
                    f.IsRequired,
                    f.IsKey,
                    Unit(f.UnitId, $"{owner}, поле {f.Code}"),
                    Registry(f.RefRegistryDefId, $"{owner}, поле {f.Code}"),
                    f.RelationKind,
                    f.OnParentDelete,
                    Level(f.LevelId, $"{owner}, поле {f.Code}"),
                    f.SystemRole))
                .ToList();

            var levels = registry.Levels
                .OrderBy(l => l.Ordinal).ThenBy(l => l.Code, StringComparer.Ordinal)
                .Select(l => new TemplatePackageRegistryLevelDto(l.Code, l.Ordinal, l.NameL10n, l.IsOptional, l.AllowsSelfNesting))
                .ToList();

            var keys = registry.Keys
                .OrderBy(k => k.Code, StringComparer.Ordinal)
                .Select(k => new TemplatePackageRegistryKeyDto(
                    k.Code,
                    k.NameL10n,
                    k.IsPrimary,
                    k.IgnoreCase,
                    k.IsActive,
                    [.. keyFields[k.Id]
                        .OrderBy(kf => kf.Ordinal)
                        .Select(kf => fieldCodes.TryGetValue(kf.RegistryFieldDefId, out var code) ? code : null)
                        .OfType<string>()]))
                .ToList();

            var entries = registry.EntriesOmitted
                ? []
                : registry.Entries
                    .Where(e => !e.IsDeleted)
                    .OrderBy(e => e.Ordinal).ThenBy(e => e.Code, StringComparer.Ordinal)
                    .Select(e => EntryDto(owner, e, values[e.Id], fieldCodes, Level))
                    .ToList();

            return new TemplatePackageRegistryDto(
                def.Code,
                def.NameL10n,
                def.IsTemporal,
                def.SourceKind,
                def.IsHierarchical,
                def.CodeMode,
                def.IsActive,
                fields,
                levels,
                keys,
                entries,
                registry.EntriesOmitted ? PermitDataOmitted : null,
                registry.Rules is null
                    ? null
                    : [.. registry.Rules
                        .OrderBy(r => r.Code, StringComparer.Ordinal)
                        .Select(r => new TemplatePackageRegistryRuleDto(
                            r.Code, r.RuleKind, r.Expression, r.Severity, r.MessageL10n, r.ParametersJson, r.IsActive))]);
        }

        private TemplatePackageRegistryEntryDto EntryDto(
            string owner,
            RegistryEntry e,
            IEnumerable<RegistryValue> values,
            Dictionary<int, string> fieldCodes,
            Func<int?, string, string?> level)
        {
            var where = $"{owner}, запис {e.Code}";
            var parent = e.ParentEntryId is { } parentId ? Entry(parentId, where)?.Entry : null;

            var valueDtos = new List<TemplatePackageRegistryValueDto>();
            foreach (var v in values)
            {
                if (!fieldCodes.TryGetValue(v.RegistryFieldDefId, out var field))
                {
                    _warnings.Add($"{where}: значення поля {v.RegistryFieldDefId.ToString(CultureInfo.InvariantCulture)}, якого немає в довіднику, — не вивантажене.");
                    continue;
                }

                valueDtos.Add(new TemplatePackageRegistryValueDto(
                    field,
                    Number(v.ValueNumeric),
                    v.ValueString,
                    v.ValueDate,
                    v.ValueBool,
                    v.ValueRefEntryId is { } refId ? Entry(refId, $"{where}, поле {field}") : null,
                    Unit(v.ValueUnitId, $"{where}, поле {field}")));
            }

            return new TemplatePackageRegistryEntryDto(
                e.Code,
                e.DisplayL10n,
                e.ValidFrom,
                e.ValidTo,
                e.Ordinal,
                e.IsActive,
                parent,
                level(e.LevelId, where),
                [.. valueDtos.OrderBy(v => v.Field, StringComparer.Ordinal)]);
        }

        public TemplatePackagePermitTypeDto PermitType(TemplatePackagePermitTypeSource permit)
        {
            var def = permit.Definition;
            var owner = $"тип дозволу {def.Code}";

            var fields = new List<TemplatePackagePermitFieldDto>();
            foreach (var meta in permit.Fields)
            {
                if (!_registryFields.TryGetValue(meta.RegistryFieldDefId, out var field))
                {
                    _warnings.Add($"{owner}: поле реєстру {meta.RegistryFieldDefId.ToString(CultureInfo.InvariantCulture)} не знайдено — надбудова не вивантажена.");
                    continue;
                }

                fields.Add(new TemplatePackagePermitFieldDto(
                    field.Registry,
                    field.Field,
                    meta.GroupCode,
                    meta.Precision,
                    meta.Scale,
                    meta.ListScope,
                    Registry(meta.ListRegistryDefId, $"{owner}, поле {field.Field}"),
                    meta.ListSiblingTableCode));
            }

            return new TemplatePackagePermitTypeDto(
                def.Code,
                def.NameL10n,
                def.Category,
                Registry(def.HeaderRegistryDefId, owner) ?? string.Empty,
                def.Version,
                def.Status,
                [.. permit.Tables
                    .OrderBy(t => t.Ordinal).ThenBy(t => t.Code, StringComparer.Ordinal)
                    .Select(t => new TemplatePackagePermitTableDto(
                        t.Code, t.NameL10n, t.Ordinal, Registry(t.RegistryDefId, $"{owner}, таблиця {t.Code}") ?? string.Empty, t.SystemRole))],
                [.. fields
                    .OrderBy(f => f.Registry, StringComparer.Ordinal)
                    .ThenBy(f => f.Field, StringComparer.Ordinal)]);
        }

        public TemplatePackagePermitGroupDto PermitGroup(PermitGroup group)
        {
            var members = new List<TemplatePackagePermitGroupMemberDto>();
            foreach (var member in group.Members.OrderBy(m => m.Ordinal))
            {
                if (_permitTypeCodes.TryGetValue(member.PermitTypeDefId, out var code))
                {
                    members.Add(new TemplatePackagePermitGroupMemberDto(code, member.Ordinal));
                }
                else
                {
                    _warnings.Add($"Група дозволів {group.Code}: тип {member.PermitTypeDefId.ToString(CultureInfo.InvariantCulture)} не знайдено — не вивантажений.");
                }
            }

            return new TemplatePackagePermitGroupDto(
                group.Code,
                group.NameL10n,
                group.DescriptionL10n,
                Registry(group.RegistryDefId, $"група дозволів {group.Code}") ?? string.Empty,
                group.IsActive,
                members);
        }
    }
}
