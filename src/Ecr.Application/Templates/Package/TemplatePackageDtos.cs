// src/Ecr.Application/Templates/Package/TemplatePackageDtos.cs
using System.Text.Json.Serialization;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Package;

// ⚠ XML-коментарі тут навмисно КОРОТКІ: генерований кеш XML-коментарів OpenAPI на межі стеку (див. коментар у
// `TemplateStructureDto.cs`). Довгі пояснення — звичайними коментарями.
//
// ⛔ У пакеті НЕМАЄ жодного Id бази (DESIGN-TEMPLATE-PACKAGE-2026-12-02 §3): усі внутрішні посилання — кодами (аркуш,
// таблиця, колонка, ключ рядка, стиль, група заголовків), усі зовнішні — кодами каталогу (одиниця, довідник, запис
// довідника = код довідника + код запису, методологія, тип дозволу). Сторож — `TemplatePackageFieldMap` і
// `TemplatePackageFieldMapTests` (Ecr.Architecture.Tests).

/// <summary>Пакет <c>ecr-template-package</c> v1: версія шаблону з залежностями, без Id бази.</summary>
/// <param name="Format">Завжди <c>ecr-template-package</c>.</param>
/// <param name="Version">Версія формату (1).</param>
/// <param name="ExportedAt">Момент експорту, UTC.</param>
/// <param name="ExportedFrom">Звідки експортовано.</param>
/// <param name="Template">Налаштування шаблону.</param>
/// <param name="TemplateVersion">Версія шаблону.</param>
/// <param name="Dependencies">Залежності за кодами.</param>
/// <param name="Warnings">Посилання, які експорт не зміг назвати кодом.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageDto(
    string Format,
    int Version,
    DateTime ExportedAt,
    TemplatePackageOriginDto ExportedFrom,
    TemplatePackageTemplateDto Template,
    TemplatePackageVersionDto TemplateVersion,
    TemplatePackageDependenciesDto Dependencies,
    IReadOnlyList<string> Warnings);

/// <summary>Походження пакета.</summary>
/// <param name="ProductVersion">Версія продукту.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageOriginDto(string? ProductVersion);

/// <summary>Налаштування шаблону.</summary>
/// <param name="Code">Код шаблону.</param>
/// <param name="NameL10n">Назва.</param>
/// <param name="Tags">Теги.</param>
/// <param name="SingleDocumentPerProject">Один документ на проєкт.</param>
/// <param name="YearEditWindow">Вікно правки року.</param>
/// <param name="MaxDocumentsPerProject">Ліміт документів на проєкт.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageTemplateDto(
    string Code,
    LocalizedText NameL10n,
    IReadOnlyList<string> Tags,
    bool SingleDocumentPerProject,
    bool YearEditWindow,
    int? MaxDocumentsPerProject);

/// <summary>Версія шаблону пакета.</summary>
/// <param name="Version">Номер версії.</param>
/// <param name="Layout">Розкладка.</param>
/// <param name="WorkflowMode">Режим погодження.</param>
/// <param name="Styles">Стилі.</param>
/// <param name="HeaderFields">Поля шапки.</param>
/// <param name="SheetGroupRules">Правила груп аркушів.</param>
/// <param name="ConditionalFormats">Умовне форматування.</param>
/// <param name="Sheets">Аркуші.</param>
/// <param name="Relations">Зв'язки таблиць.</param>
/// <param name="CalculationBindings">Прив'язки розрахунку; null — пакет без них.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageVersionDto(
    string Version,
    TemplateLayout Layout,
    WorkflowMode WorkflowMode,
    IReadOnlyList<TemplatePackageStyleDto> Styles,
    IReadOnlyList<TemplatePackageHeaderFieldDto> HeaderFields,
    IReadOnlyList<TemplatePackageSheetGroupRuleDto> SheetGroupRules,
    IReadOnlyList<TemplatePackageConditionalFormatDto> ConditionalFormats,
    IReadOnlyList<TemplatePackageSheetDto> Sheets,
    IReadOnlyList<TemplatePackageRelationDto> Relations,
    IReadOnlyList<TemplatePackageCalculationBindingDto>? CalculationBindings = null);

// CalculationBindings (D-588): прив'язки розрахунку колонок версії (`cfg.CalculationBinding`) — на рівні версії, бо
// колонка адресується тією самою трійкою аркуш/таблиця/колонка, що й каскад. `null` — пакет до появи поля (прив'язок не
// несе: імпорт попереджає, а не вигадує); `[]` — у версії прив'язок немає.
// Column: колонка-приймач; TableDefId виводиться з неї (як у ручному записі).
// Methodology: код методології. Output: код виходу (чи видимої формули) методології.
// Match: предикат — плаский JSON-об'єкт; ключі-колонки (у базі — ColumnDefId рядком) — шляхом «АРКУШ/ТАБЛИЦЯ/КОЛОНКА»
// (`TemplatePackageBindingMatch`), решта ключів — як є.
/// <summary>Прив'язка розрахунку колонки.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageCalculationBindingDto(
    TemplatePackageColumnRefDto Column,
    string Methodology,
    string Output,
    bool IsActive,
    string Match);

/// <summary>Стиль версії.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageStyleDto(
    string Code,
    string? FontName,
    string? FontSize,
    bool IsBold,
    bool IsItalic,
    int? ForegroundArgb,
    int? BackgroundArgb,
    string? BorderJson,
    byte? HorizontalAlign,
    byte? VerticalAlign,
    bool WrapText,
    string? NumberFormat);

// LookupRegistry: Код довідника списку.
/// <summary>Поле шапки документа.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageHeaderFieldDto(
    string Code,
    LocalizedText LabelL10n,
    int Ordinal,
    CellDataType DataType,
    bool IsRequired,
    string? LookupRegistry,
    string? SystemRole = null);

/// <summary>Правило складу групи аркушів.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageSheetGroupRuleDto(string SheetGroup, byte RuleKind, string? TargetGroup);

/// <summary>Правило умовного форматування.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageConditionalFormatDto(
    string ColumnCode,
    int Ordinal,
    string Operator,
    string? Value,
    string? ValueTo,
    string? BackgroundHex,
    string? ForegroundHex,
    bool IsBold,
    string Scope,
    string? TableCode,
    IReadOnlyList<string>? RowKeys,
    string? RefColumnCode,
    string? Pattern);

/// <summary>Аркуш.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageSheetDto(
    string Code,
    LocalizedText NameL10n,
    int Ordinal,
    string? SheetGroup,
    bool IsMandatory,
    bool IsCopyable,
    bool IsVisible,
    IReadOnlyList<TemplatePackageTableDto> Tables);

// HeaderStyle: Код стилю шапки.
// RowExclusion: Правило «рядок не рахується».
// ZeroInputMonthGivesZeroResults: an all-zero input month gives zero calculated results when read as a source.
// Always exported; null - a package of an older build: the former rules are filled in on import (TemplatePackageFormerReaderRules).
/// <summary>Таблиця аркуша.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageTableDto(
    string Code,
    LocalizedText NameL10n,
    int Ordinal,
    TableLayoutKind LayoutKind,
    TableRowMode RowMode,
    int? MaxDynamicRows,
    string? HeaderStyle,
    CellStorageMode StorageMode,
    IReadOnlyList<TemplatePackageHeaderGroupDto> HeaderGroups,
    IReadOnlyList<TemplatePackageColumnDto> Columns,
    IReadOnlyList<TemplatePackageRowDto> Rows,
    IReadOnlyList<TemplatePackageFormulaDto> Formulas,
    IReadOnlyList<TemplatePackageValidationRuleDto> ValidationRules,
    IReadOnlyList<TemplatePackageMonthInputAliasDto> MonthInputAliases,
    TemplatePackageRowExclusionDto? RowExclusion,
    bool? ZeroInputMonthGivesZeroResults = null);

// Parent: Код батьківської групи.
/// <summary>Група заголовків колонок.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageHeaderGroupDto(string Code, string? Parent, int Ordinal, LocalizedText HeaderL10n);

// HeaderGroup: Код групи заголовків.
// LookupRegistry: Код довідника списку.
// CascadeFrom: Колонка-джерело каскаду.
// Unit: Код одиниці.
// Style: Код стилю.
// ShowTotal: false - the page shows no total under the column. Written only then: without the field the total is shown, and the package
// of a template that never used the setting stays readable by an older build.
/// <summary>Колонка.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageColumnDto(
    string Code,
    LocalizedText HeaderL10n,
    int Ordinal,
    CellDataType DataType,
    byte? Precision,
    byte? Scale,
    bool IsReadOnly,
    bool IsRequired,
    bool IsHidden,
    int? WidthPx,
    string? HeaderGroup,
    bool IsMonthColumn,
    byte? MonthNumber,
    string? DefaultValue,
    string? DisplayFormat,
    string? LookupRegistry,
    string? LookupFilter,
    TemplatePackageColumnRefDto? CascadeFrom,
    string? Unit,
    bool IsBusinessKey,
    bool IsScopeField,
    bool IsIndexed,
    string? Style,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ShowTotal = null);

/// <summary>Колонка версії за кодами.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageColumnRefDto(string Sheet, string Table, string Column);

/// <summary>Таблиця версії за кодами.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageTableRefDto(string Sheet, string Table);

// ParentRowKey: Ключ батьківського рядка.
// Style: Код стилю.
// CellDefaults: Дефолти комірок: код колонки → текст.
// ExportName: ✎ no-hardcode-templates — «назва для розрахунків» (null — ключ рядка, "" — не експортується).
// ExportAliases: ✎ no-hardcode-templates — імена, які рядок дає як запасне джерело, → пріоритет.
// CalculationRole: ✎ no-hardcode PR11 — роль рядка в розрахунку місячних колонок (null — рядок вводу).
// CalculationTarget: short formula target of a calculated row (null - only the full key addresses it).
// MonthNumber: month of the row in a year table with months in rows (null - that of the row above it, or every month).
// Unit: code of the unit of the numbers of the row (null - none, also in packages of older builds). Limits belong to the unit itself and
// are not in the package.
/// <summary>Рядок таблиці.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRowDto(
    string RowKey,
    int Ordinal,
    LocalizedText LabelL10n,
    RowKind RowKind,
    string? ParentRowKey,
    bool IsReadOnly,
    string? Style,
    IReadOnlyDictionary<string, string>? CellDefaults,
    string? ExportName = null,
    IReadOnlyDictionary<string, int>? ExportAliases = null,
    RowCalculationRole? CalculationRole = null,
    string? CalculationTarget = null,
    byte? MonthNumber = null,
    string? Unit = null);

// Column: Код колонки-цілі.
// RowKey: Ключ рядка-цілі.
/// <summary>Формула.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageFormulaDto(
    FormulaScope Scope,
    string? Column,
    string? RowKey,
    ExpressionDialect Dialect,
    string Expression,
    bool IsCrossSheet,
    bool IsSnapshot,
    bool AllowManualOverride);

// Column: Код колонки (правило рівня колонки).
/// <summary>Правило валідації.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageValidationRuleDto(
    string Code,
    ValidationSeverity Severity,
    byte Scope,
    string? Column,
    string Expression,
    LocalizedText MessageL10n,
    bool IsActive);

/// <summary>Псевдонім місячного входу.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageMonthInputAliasDto(string Alias, byte MonthNumber, string Column);

// CountedEntries: Записи довідника, при яких рядок рахується.
/// <summary>Правило «рядок не рахується».</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRowExclusionDto(
    string StatusColumn,
    IReadOnlyList<TemplatePackageEntryRefDto> CountedEntries,
    bool EmptyIsExcluded,
    bool StatusRequired);

/// <summary>Запис довідника за кодами.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageEntryRefDto(string Registry, string Entry);

/// <summary>Зв'язок таблиць.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRelationDto(
    string Code,
    TemplatePackageTableRefDto Source,
    TemplatePackageTableRefDto Target,
    TableRelationKind RelationKind,
    string MatchJson,
    string? MapJson,
    byte OnSourceChange,
    bool IsActive);

/// <summary>Залежності версії.</summary>
/// <param name="Units">Одиниці (лише посилання).</param>
/// <param name="Methodologies">Методології (лише посилання).</param>
/// <param name="Registries">Довідники з описом і записами.</param>
/// <param name="PermitTypes">Типи дозволів.</param>
/// <param name="PermitGroups">Групи типів дозволів.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageDependenciesDto(
    IReadOnlyList<TemplatePackageUnitRefDto> Units,
    IReadOnlyList<TemplatePackageMethodologyRefDto> Methodologies,
    IReadOnlyList<TemplatePackageRegistryDto> Registries,
    IReadOnlyList<TemplatePackagePermitTypeDto> PermitTypes,
    IReadOnlyList<TemplatePackagePermitGroupDto> PermitGroups);

/// <summary>Одиниця за кодом каталогу.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageUnitRefDto(string Code, LocalizedText SymbolL10n);

/// <summary>Методологія за кодом.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageMethodologyRefDto(string Code);

// EntriesOmitted: Чому записів немає (permitData); null — записи всі.
/// <summary>Довідник: опис і записи.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryDto(
    string Code,
    LocalizedText NameL10n,
    bool IsTemporal,
    RegistrySourceKind SourceKind,
    bool IsHierarchical,
    RegistryCodeMode CodeMode,
    bool IsActive,
    IReadOnlyList<TemplatePackageRegistryFieldDto> Fields,
    IReadOnlyList<TemplatePackageRegistryLevelDto> Levels,
    IReadOnlyList<TemplatePackageRegistryKeyDto> Keys,
    IReadOnlyList<TemplatePackageRegistryEntryDto> Entries,
    string? EntriesOmitted,
    IReadOnlyList<TemplatePackageRegistryRuleDto>? Rules = null);

// Rules: правила довідника (RegistryRuleDef) за кодами; null — пакет до появи поля (читається як і раніше).

/// <summary>Правило довідника.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryRuleDto(
    string Code,
    RegistryRuleKind RuleKind,
    string Expression,
    ValidationSeverity Severity,
    LocalizedText MessageL10n,
    string? ParametersJson,
    bool IsActive);

// RefRegistry: Код довідника посилання.
// Level: Код рівня.
/// <summary>Поле довідника.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryFieldDto(
    string Code,
    LocalizedText NameL10n,
    CellDataType DataType,
    int Ordinal,
    bool IsRequired,
    bool IsKey,
    string? Unit,
    string? RefRegistry,
    RegistryRelationKind RelationKind,
    ParentDeletePolicy OnParentDelete,
    string? Level,
    string? SystemRole = null);

/// <summary>Рівень ієрархічного довідника.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryLevelDto(
    string Code, int Ordinal, LocalizedText NameL10n, bool IsOptional, bool AllowsSelfNesting);

// Fields: Коди полів у порядку ключа.
/// <summary>Ключ довідника.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryKeyDto(
    string Code, LocalizedText NameL10n, bool IsPrimary, bool IgnoreCase, bool IsActive, IReadOnlyList<string> Fields);

// Parent: Код батьківського запису.
// Level: Код рівня.
/// <summary>Запис довідника.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryEntryDto(
    string Code,
    LocalizedText DisplayL10n,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    int Ordinal,
    bool IsActive,
    string? Parent,
    string? Level,
    IReadOnlyList<TemplatePackageRegistryValueDto> Values);

// Numeric: Число рядком (інваріантна культура).
// Ref: Запис, на який посилається значення.
// Unit: Код одиниці значення.
/// <summary>Значення поля запису.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackageRegistryValueDto(
    string Field,
    string? Numeric,
    string? Text,
    DateTime? Date,
    bool? Bool,
    TemplatePackageEntryRefDto? Ref,
    string? Unit);

// HeaderRegistry: Код реєстру шапки.
/// <summary>Тип дозволу.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackagePermitTypeDto(
    string Code,
    LocalizedText NameL10n,
    PermitCategory Category,
    string HeaderRegistry,
    int Version,
    PermitTypeStatus Status,
    IReadOnlyList<TemplatePackagePermitTableDto> Tables,
    IReadOnlyList<TemplatePackagePermitFieldDto> Fields);

/// <summary>Таблиця типу дозволу.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackagePermitTableDto(
    string Code, LocalizedText NameL10n, int Ordinal, string Registry, string? SystemRole = null);

// Registry: Код реєстру поля.
// Field: Код поля.
// ListRegistry: Код реєстру переліку.
/// <summary>Надбудова дозволу над полем реєстру.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackagePermitFieldDto(
    string Registry,
    string Field,
    string? GroupCode,
    byte? Precision,
    byte? Scale,
    PermitListScope? ListScope,
    string? ListRegistry,
    string? ListSiblingTableCode);

// Registry: Код прихованого реєстру групи.
/// <summary>Група типів дозволів.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackagePermitGroupDto(
    string Code,
    LocalizedText NameL10n,
    LocalizedText DescriptionL10n,
    string Registry,
    bool IsActive,
    IReadOnlyList<TemplatePackagePermitGroupMemberDto> Members);

/// <summary>Тип дозволу в складі групи.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplatePackagePermitGroupMemberDto(string PermitType, int Ordinal);
