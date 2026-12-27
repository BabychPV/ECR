// src/Ecr.Application/Templates/Package/TemplatePackageFieldMap.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Templates.Package;

/// <summary>
/// Рішення по кожній збережуваній властивості кожної сутності шаблону: переноситься в пакет
/// (<see cref="TemplatePackageMapper"/>) чи ні — і чому.
/// </summary>
/// <remarks>
/// ⛔ Сторож <c>TemplatePackageFieldMapTests</c> (Ecr.Architecture.Tests) бере властивості з МОДЕЛІ EF і вимагає, щоб
/// кожна була тут в одному з двох переліків, а кожне ім'я тут існувало в моделі. Нове поле сутності без рішення робить
/// його червоним — пакет не загубить його мовчки. Додаючи поле в <see cref="Decision.Exported"/>, додайте його й у мапер.
/// </remarks>
public static class TemplatePackageFieldMap
{
    // Спільні причини.
    private const string DbId = "Id бази: у пакеті посилання лише кодами";
    private const string Parent = "Id власника: у пакеті — вкладеність";
    private const string Audit = "аудит (хто/коли): не переноситься за рішенням";
    private const string SoftDelete = "м'яко видалене не вивантажується, сам прапорець не потрібен";

    /// <summary>Рішення по одній сутності.</summary>
    /// <param name="Exported">Властивості, що переносяться (під своїм іменем або перекладені в код).</param>
    /// <param name="NotExported">Властивості, що НЕ переносяться: ім'я → причина.</param>
    public sealed record Decision(
        IReadOnlySet<string> Exported, IReadOnlyDictionary<string, string> NotExported);

    /// <summary>Рішення за типом сутності.</summary>
    public static IReadOnlyDictionary<Type, Decision> Entities { get; } = new Dictionary<Type, Decision>
    {
        [typeof(Template)] = Make(
            ["Code", "NameL10n", "TagsJson", "SingleDocumentPerProject", "YearEditWindow", "MaxDocumentsPerProject"],
            new()
            {
                ["Id"] = DbId,
                ["IsActive"] = "стан обігу (архів) у системі-джерелі, не налаштування шаблону",
                ["ArchivedAt"] = Audit,
                ["CreatedAt"] = Audit,
                ["CreatedByUserId"] = Audit,
                ["SourceState"] = "стан джерела документа — не переноситься за рішенням",
                ["SourcePolicy"] = "політика джерела документа — налаштовується на місці, не переноситься за рішенням",
                ["SourceRecalculateDependents"] = "аварійний вимикач джерела документа — налаштовується на місці",
                ["SourceStateChangedAt"] = Audit,
            }),

        [typeof(TemplateVersion)] = Make(
            ["Version", "Layout", "WorkflowMode"],
            new()
            {
                ["Id"] = DbId,
                ["TemplateId"] = Parent,
                ["Status"] = "імпорт створює лише чернетку (рішення 4)",
                ["EnforcesUnitLimits"] = "a version made since the unit limits exist enforces them; an import makes such a version",
                ["ClonedFromVersionId"] = DbId,
                ["PresentationRevision"] = "лічильник кешу системи-джерела",
                ["SourceWorkbookHash"] = "хеш книги первинного імпорту з Excel — не стосується пакета",
                ["PublishedAt"] = Audit,
                ["PublishedByUserId"] = Audit,
                ["CreatedAt"] = Audit,
                ["CreatedByUserId"] = Audit,
                ["UpdatedAt"] = Audit,
                ["UpdatedByUserId"] = Audit,
                ["DeprecatedAt"] = Audit,
                ["DeprecatedByUserId"] = Audit,
            }),

        [typeof(SheetDef)] = Make(
            ["Code", "NameL10n", "Ordinal", "SheetGroup", "IsMandatory", "IsCopyable", "IsVisible"],
            new()
            {
                ["Id"] = DbId,
                ["TemplateVersionId"] = Parent,
                ["IsDeleted"] = SoftDelete,
                ["DeletedAt"] = Audit,
                ["DeletedByUserId"] = Audit,
            }),

        [typeof(TableDef)] = Make(
            ["Code", "NameL10n", "Ordinal", "LayoutKind", "RowMode", "MaxDynamicRows", "HeaderStyleId", "StorageMode",
             "RowExclusionJson", "ZeroInputMonthGivesZeroResults"],
            new()
            {
                ["Id"] = DbId,
                ["SheetDefId"] = Parent,
                ["IsDeleted"] = SoftDelete,
                ["DeletedAt"] = Audit,
                ["DeletedByUserId"] = Audit,
            }),

        [typeof(ColumnDef)] = Make(
            ["Code", "HeaderL10n", "Ordinal", "DataType", "Precision", "Scale", "IsReadOnly", "IsRequired", "IsHidden",
             "WidthPx", "HeaderGroupId", "IsMonthColumn", "MonthNumber", "DefaultValue", "DisplayFormat",
             "LookupRegistryDefId", "LookupFilter", "CascadeFromColumnId", "UnitId", "IsBusinessKey", "IsScopeField",
             "IsIndexed", "StyleId", "ShowTotal"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = Parent,
                ["IsDeleted"] = SoftDelete,
                ["DeletedAt"] = Audit,
                ["DeletedByUserId"] = Audit,
            }),

        [typeof(RowDef)] = Make(
            ["RowKeyValue", "Ordinal", "LabelL10n", "RowKind", "ParentRowDefId", "IsReadOnly", "StyleId",
             "CellDefaultsJson", "ExportName", "ExportAliasesJson", "CalculationRole", "CalculationTarget", "MonthNumber", "UnitId"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = Parent,
                ["IsDeleted"] = SoftDelete,
                ["DeletedAt"] = Audit,
                ["DeletedByUserId"] = Audit,
            }),

        [typeof(ColumnHeaderGroupDef)] = Make(
            ["Code", "ParentGroupId", "Ordinal", "HeaderL10n"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = Parent,
            }),

        [typeof(FormulaDef)] = Make(
            ["Scope", "ColumnDefId", "RowDefId", "Dialect", "Expression", "IsCrossSheet", "IsSnapshot",
             "AllowManualOverride"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = Parent,
                ["EvaluationOrder"] = "рахується заново при публікації (топологічний порядок)",
                ["IsDeleted"] = SoftDelete,
            }),

        [typeof(ValidationRule)] = Make(
            ["Code", "Severity", "Scope", "ColumnDefId", "Expression", "MessageL10n", "IsActive"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = Parent,
            }),

        [typeof(StyleDef)] = Make(
            ["Code", "FontName", "FontSize", "IsBold", "IsItalic", "ForegroundArgb", "BackgroundArgb", "BorderJson",
             "HorizontalAlign", "VerticalAlign", "WrapText", "NumberFormat"],
            new()
            {
                ["Id"] = DbId,
                ["TemplateVersionId"] = Parent,
            }),

        [typeof(ConditionalFormatRule)] = Make(
            ["ColumnCode", "Ordinal", "Operator", "Value", "ValueTo", "BackgroundHex", "ForegroundHex", "IsBold",
             "Scope", "TableCode", "RowKeys", "RefColumnCode", "Pattern"],
            new()
            {
                ["Id"] = DbId,
                ["TemplateVersionId"] = Parent,
            }),

        [typeof(HeaderFieldDef)] = Make(
            ["Code", "LabelL10n", "Ordinal", "DataType", "IsRequired", "LookupRegistryDefId", "SystemRole"],
            new()
            {
                ["Id"] = DbId,
                ["TemplateVersionId"] = Parent,
                ["IsDeleted"] = SoftDelete,
                ["DeletedAt"] = Audit,
                ["DeletedByUserId"] = Audit,
            }),

        [typeof(TableRelationDef)] = Make(
            ["Code", "SourceTableDefId", "TargetTableDefId", "RelationKind", "MatchJson", "MapJson", "OnSourceChange",
             "IsActive"],
            new()
            {
                ["Id"] = DbId,
            }),

        [typeof(MonthInputAlias)] = Make(
            ["Alias", "MonthNumber", "ColumnDefId"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = Parent,
            }),

        // D-588: колонка — шляхом, методологія — кодом, ключі предиката — шляхами (TemplatePackageBindingMatch).
        [typeof(CalculationBinding)] = Make(
            ["ColumnDefId", "MethodologyId", "OutputCode", "MatchJson", "IsActive"],
            new()
            {
                ["Id"] = DbId,
                ["TableDefId"] = "виводиться з колонки-приймача (як у ручному записі прив'язки)",
            }),

        [typeof(RegistryRuleDef)] = Make(
            ["Code", "RuleKind", "Expression", "Severity", "MessageL10n", "ParametersJson", "IsActive"],
            new()
            {
                ["Id"] = DbId,
                ["RegistryDefId"] = Parent,
            }),

        [typeof(SheetGroupRule)] = Make(
            ["SheetGroup", "RuleKind", "TargetGroup"],
            new()
            {
                ["Id"] = DbId,
                ["TemplateVersionId"] = Parent,
            }),
    };

    /// <summary>
    /// Властивості, які запис імпорту (<c>TemplatePackageDraftWriter</c>) ставить ВІДДЗЕРКАЛЕННЯМ, бо ручний конструктор
    /// їх не задає взагалі (переносить їх лише клон, теж віддзеркаленням). Будь-яка інша властивість — лише методами домену.
    /// </summary>
    /// <remarks>
    /// ⛔ Єдиний перелік: запис відмовляє на властивості поза ним, а сторож <c>TemplatePackageFieldMapTests</c> звіряє його
    /// з викликами в коді запису.
    /// </remarks>
    public static IReadOnlySet<string> ReflectionSet { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "ColumnDef.IsBusinessKey",
        "ColumnDef.IsScopeField",
        "ColumnDef.IsIndexed",
        "ColumnDef.CascadeFromColumnId",
        "FormulaDef.IsCrossSheet",
        "FormulaDef.IsSnapshot",
        "Template.TagsJson",
    };

    private static Decision Make(string[] exported, Dictionary<string, string> notExported)
        => new(new HashSet<string>(exported, StringComparer.Ordinal), notExported);
}
