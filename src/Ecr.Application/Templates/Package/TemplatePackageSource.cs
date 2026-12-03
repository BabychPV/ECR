// src/Ecr.Application/Templates/Package/TemplatePackageSource.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Package;

/// <summary>
/// Сирий граф версії шаблону з залежностями, як його прочитав <see cref="Ports.ITemplatePackageReader"/> (сутності
/// домену з Id бази). <see cref="TemplatePackageMapper"/> перетворює його на пакет без жодного Id.
/// </summary>
/// <param name="Template">Шаблон версії.</param>
/// <param name="Version">Версія з аркушами, таблицями, колонками, рядками, формулами, правилами, групами заголовків і полями шапки.</param>
/// <param name="Styles">Стилі версії.</param>
/// <param name="ConditionalFormats">Умовне форматування версії.</param>
/// <param name="SheetGroupRules">Правила складу груп аркушів.</param>
/// <param name="Relations">Зв'язки таблиць версії.</param>
/// <param name="MonthInputAliases">Псевдоніми місячних входів таблиць версії.</param>
/// <param name="MethodologyCodes">Коди методологій, на які посилаються прив'язки розрахунку таблиць версії.</param>
/// <param name="Units">Каталог одиниць: Id → код і позначення.</param>
/// <param name="Registries">Довідники-залежності (замикання за посиланнями полів).</param>
/// <param name="EntryKeys">
/// Id запису → (код довідника, код запису) для записів, на які посилається граф, але яких немає серед вивантажених
/// записів (видалені, записи довідника без вивантажених записів).
/// </param>
/// <param name="PermitTypes">Типи дозволів, на які посилається шаблон.</param>
/// <param name="PermitGroups">Групи типів дозволів, на які посилається шаблон.</param>
/// <param name="CalculationBindings">
/// Прив'язки розрахунку таблиць версії з кодами методологій (D-588); <c>null</c> — не читались.
/// </param>
public sealed record TemplatePackageSource(
    Template Template,
    TemplateVersion Version,
    IReadOnlyList<StyleDef> Styles,
    IReadOnlyList<ConditionalFormatRule> ConditionalFormats,
    IReadOnlyList<SheetGroupRule> SheetGroupRules,
    IReadOnlyList<TableRelationDef> Relations,
    IReadOnlyList<MonthInputAlias> MonthInputAliases,
    IReadOnlyList<string> MethodologyCodes,
    IReadOnlyDictionary<int, TemplatePackageUnitSource> Units,
    IReadOnlyList<TemplatePackageRegistrySource> Registries,
    IReadOnlyDictionary<long, TemplatePackageEntryKey> EntryKeys,
    IReadOnlyList<TemplatePackagePermitTypeSource> PermitTypes,
    IReadOnlyList<PermitGroup> PermitGroups,
    IReadOnlyList<TemplatePackageBindingSource>? CalculationBindings = null);

/// <summary>Прив'язка розрахунку з кодом методології.</summary>
/// <param name="Binding">Прив'язка (Id бази).</param>
/// <param name="MethodologyCode">Код методології.</param>
public sealed record TemplatePackageBindingSource(CalculationBinding Binding, string MethodologyCode);

/// <summary>Одиниця каталогу.</summary>
/// <param name="Code">Код одиниці.</param>
/// <param name="SymbolL10n">Позначення.</param>
public sealed record TemplatePackageUnitSource(string Code, LocalizedText SymbolL10n);

/// <summary>Запис довідника за кодами.</summary>
/// <param name="Registry">Код довідника.</param>
/// <param name="Entry">Код запису.</param>
public readonly record struct TemplatePackageEntryKey(string Registry, string Entry);

/// <summary>Довідник-залежність.</summary>
/// <param name="Definition">Довідник.</param>
/// <param name="Fields">Поля.</param>
/// <param name="Levels">Рівні.</param>
/// <param name="Keys">Ключі.</param>
/// <param name="KeyFields">Поля ключів.</param>
/// <param name="Entries">Невидалені записи; порожньо, коли <paramref name="EntriesOmitted"/>.</param>
/// <param name="Values">Значення полів <paramref name="Entries"/>.</param>
/// <param name="Rules">Правила довідника; <c>null</c> — не читались.</param>
/// <param name="EntriesOmitted">
/// Записи не вивантажуються: реєстр належить типу дозволу чи групі — його записи це самі дозволи (рішення 12 людини).
/// </param>
public sealed record TemplatePackageRegistrySource(
    RegistryDef Definition,
    IReadOnlyList<RegistryFieldDef> Fields,
    IReadOnlyList<RegistryLevelDef> Levels,
    IReadOnlyList<RegistryKeyDef> Keys,
    IReadOnlyList<RegistryKeyField> KeyFields,
    IReadOnlyList<RegistryEntry> Entries,
    IReadOnlyList<RegistryValue> Values,
    bool EntriesOmitted,
    IReadOnlyList<RegistryRuleDef>? Rules = null);

/// <summary>Тип дозволу з таблицями й надбудовами полів.</summary>
/// <param name="Definition">Тип дозволу.</param>
/// <param name="Tables">Таблиці типу.</param>
/// <param name="Fields">Надбудови полів реєстрів типу.</param>
public sealed record TemplatePackagePermitTypeSource(
    PermitTypeDef Definition,
    IReadOnlyList<PermitTypeTable> Tables,
    IReadOnlyList<PermitFieldMeta> Fields);
