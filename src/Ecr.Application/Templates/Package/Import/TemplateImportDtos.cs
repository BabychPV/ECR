// src/Ecr.Application/Templates/Package/Import/TemplateImportDtos.cs
using System.Text.Json.Serialization;
using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Package.Import;

// ⚠ XML-коментарі тут навмисно КОРОТКІ (кеш XML-коментарів OpenAPI на межі стеку, див. `TemplateStructureDto.cs`).
// ⛔ Невідомі властивості JSON відхиляються (`JsonUnmappedMemberHandling.Disallow`): тіло імпорту — не місце для
// «зайвих» полів, які сьогодні мовчки ігноруються, а завтра щось означатимуть (mass assignment).

/// <summary>Запит імпорту пакета шаблону.</summary>
/// <param name="Package">Пакет <c>ecr-template-package</c> v1.</param>
/// <param name="Accept">Явні згоди на створення й доповнення залежностей.</param>
/// <param name="PlanHash">Хеш плану зі звіту сухого прогону (для запису обов'язковий).</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplateImportRequest(
    TemplatePackageDto Package,
    TemplateImportAcceptDto? Accept,
    string? PlanHash);

/// <summary>Згоди на залежності: без коду в переліку залежність не чіпається.</summary>
/// <param name="CreateRegistries">Відсутні довідники, які створити.</param>
/// <param name="ExtendRegistries">Наявні довідники, у які додати відсутнє.</param>
/// <param name="CreatePermitTypes">Відсутні типи дозволів, які створити.</param>
/// <param name="ExtendPermitTypes">Наявні типи дозволів, у які додати відсутнє.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplateImportAcceptDto(
    IReadOnlyList<string>? CreateRegistries,
    IReadOnlyList<string>? ExtendRegistries,
    IReadOnlyList<string>? CreatePermitTypes,
    IReadOnlyList<string>? ExtendPermitTypes);

/// <summary>Звіт імпорту — однаковий для сухого прогону й запису.</summary>
/// <param name="DryRun">Чи сухий прогін.</param>
/// <param name="Applied">Чи записано хоч щось.</param>
/// <param name="Outcome"><c>planned</c>, <c>created</c>, <c>unchanged</c>, <c>blocked</c>, <c>conflict</c>.</param>
/// <param name="PlanHash">Хеш плану: надіслати з записом.</param>
/// <param name="PackageSha256">SHA-256 пакета.</param>
/// <param name="Template">Що буде з шаблоном.</param>
/// <param name="Registries">Довідники-залежності.</param>
/// <param name="PermitTypes">Типи дозволів.</param>
/// <param name="PermitGroups">Групи типів дозволів.</param>
/// <param name="Blockers">Що не дає імпортувати.</param>
/// <param name="Warnings">Попередження.</param>
/// <param name="SsrsImpact">Вплив на звіти (лише нова версія наявного шаблону).</param>
/// <param name="Renames">Перейменування під час імпорту.</param>
public sealed record TemplateImportReportDto(
    bool DryRun,
    bool Applied,
    string Outcome,
    string PlanHash,
    string PackageSha256,
    TemplateImportTemplatePlanDto Template,
    IReadOnlyList<TemplateImportDependencyDto> Registries,
    IReadOnlyList<TemplateImportDependencyDto> PermitTypes,
    IReadOnlyList<TemplateImportDependencyDto> PermitGroups,
    IReadOnlyList<TemplateImportIssueDto> Blockers,
    IReadOnlyList<TemplateImportIssueDto> Warnings,
    TemplateImportSsrsImpactDto? SsrsImpact,
    IReadOnlyList<TemplateImportRenameDto> Renames)
{
    /// <summary>Права, яких бракує викликачу для залежностей, що потребують згоди (створення чи доповнення).</summary>
    public IReadOnlyList<string> MissingPermissions { get; init; } = [];

    /// <summary>Зауваження перевірок публікації по створеній чернетці (не заважають створенню).</summary>
    public IReadOnlyList<TemplateImportIssueDto> PublishBlockers { get; init; } = [];

    /// <summary>
    /// <c>true</c> — <see cref="PublishBlockers"/> лише ЧАСТИНА перевірок публікації (вирази формул); остаточний вердикт дає
    /// публікація.
    /// </summary>
    public bool PublishBlockersPartial { get; init; }

    /// <summary>Створена чернетка; <c>null</c> — нічого не створено.</summary>
    public int? TemplateVersionId { get; init; }
}

/// <summary>План шаблону.</summary>
/// <param name="Code">Код шаблону.</param>
/// <param name="Mode"><c>new</c> або <c>newVersionOfExisting</c>.</param>
/// <param name="Version">Номер чернетки, яку буде створено.</param>
/// <param name="RequestedVersion">Номер із пакета, якщо він зайнятий і замінений.</param>
/// <param name="Sheets">Аркушів.</param>
/// <param name="Tables">Таблиць.</param>
/// <param name="Columns">Колонок.</param>
/// <param name="Rows">Рядків.</param>
/// <param name="Formulas">Формул.</param>
public sealed record TemplateImportTemplatePlanDto(
    string Code,
    string Mode,
    string Version,
    string? RequestedVersion,
    int Sheets,
    int Tables,
    int Columns,
    int Rows,
    int Formulas)
{
    /// <summary>Прив'язок розрахунку, які буде створено (D-588).</summary>
    public int CalculationBindings { get; init; }

    /// <summary>Прив'язки розрахунку за методологіями.</summary>
    public IReadOnlyList<TemplateImportBindingCountDto> CalculationBindingsByMethodology { get; init; } = [];
}

/// <summary>Прив'язки розрахунку однієї методології.</summary>
/// <param name="Methodology">Код методології.</param>
/// <param name="Count">Скільки прив'язок.</param>
/// <param name="Inactive">Із них вимкнених.</param>
public sealed record TemplateImportBindingCountDto(string Methodology, int Count, int Inactive);

/// <summary>Залежність (довідник, тип чи група дозволів).</summary>
/// <param name="Code">Код.</param>
/// <param name="Status"><c>same</c>, <c>missing</c>, <c>differs</c>, <c>incompatible</c>, <c>inaccessible</c>.</param>
/// <param name="Required">Чи без неї шаблон не працює.</param>
/// <param name="RequiredBy">Хто її потребує (обрізаний перелік).</param>
/// <param name="Additions">Що буде додано (missing — усе; differs — відсутнє).</param>
/// <param name="RequiredAdditions">Відсутнє, без чого шаблон не працює.</param>
/// <param name="ExistingDifferences">Розбіжності наявного (не змінюються).</param>
/// <param name="ExistingDifferencesTotal">Скільки розбіжностей усього.</param>
/// <param name="Reason">Причина несумісності: <c>код: пояснення</c> (кілька — через <c>; </c>).</param>
public sealed record TemplateImportDependencyDto(
    string Code,
    string Status,
    bool Required,
    IReadOnlyList<string> RequiredBy,
    TemplateImportAdditionsDto? Additions,
    IReadOnlyList<string> RequiredAdditions,
    IReadOnlyList<string> ExistingDifferences,
    int ExistingDifferencesTotal,
    string? Reason)
{
    /// <summary>
    /// Лише в довідників: власник реєстру — <c>permitType КОД</c> чи <c>permitGroup КОД</c>. Такий реєстр створює й доповнює
    /// ручний шлях власника; згода, права й блокери — на власникові, статус тут лише довідковий.
    /// </summary>
    public string? OwnedBy { get; init; }

    /// <summary>Причини несумісності з ключами каталогу й параметрами (<see cref="Reason"/> — лише запасний текст).</summary>
    public IReadOnlyList<TemplateImportReasonDto> Reasons { get; init; } = [];
}

/// <summary>Що буде додано в залежність.</summary>
/// <param name="Total">Скільки всього.</param>
/// <param name="Items">Перелік (обрізаний): <c>field:CODE</c>, <c>level:CODE</c>, <c>entry:CODE</c>; типу — <c>table:T</c>, <c>column:T.C</c>, <c>rule:…</c>, <c>choice:T.C=…</c>; групи — <c>member:CODE</c>.</param>
public sealed record TemplateImportAdditionsDto(int Total, IReadOnlyList<string> Items);

/// <summary>Зауваження плану.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="Location">Де (аркуш/таблиця/…).</param>
/// <param name="Detail">Українське пояснення — лише запасний текст для журналів і споживачів API, НЕ для показу в інтерфейсі.</param>
public sealed record TemplateImportIssueDto(string Kind, string Location, string Detail)
{
    /// <summary>Ключ каталогу тексту для людини (en/ru/kz); параметри — у <see cref="Params"/>.</summary>
    public string? MessageKey { get; init; }

    /// <summary>Дані для тексту (коди, лічильники, назви) — без прози.</summary>
    public IReadOnlyDictionary<string, string>? Params { get; init; }
}

/// <summary>Причина несумісності залежності.</summary>
/// <param name="Code">Код причини.</param>
/// <param name="MessageKey">Ключ каталогу тексту.</param>
/// <param name="Params">Дані для тексту.</param>
/// <param name="Detail">Запасний український текст (не для інтерфейсу).</param>
public sealed record TemplateImportReasonDto(
    string Code, string MessageKey, IReadOnlyDictionary<string, string> Params, string Detail);

/// <summary>Вплив на стабільні в'юхи SSRS (порівняння з опублікованими версіями за кодами).</summary>
/// <param name="NewColumns">Нові колонки — в'юхи розширяться.</param>
/// <param name="RemovedColumns">Колонки, яких немає в новій версії — лишаться порожніми.</param>
/// <param name="TypeFamilyChanges">Зміна родини типу — публікацію буде відхилено (D-478).</param>
/// <param name="RemovedTables">Аркуші/таблиці, чиї коди зникли.</param>
/// <param name="WideTables">Таблиці понад 1000 колонок.</param>
public sealed record TemplateImportSsrsImpactDto(
    IReadOnlyList<string> NewColumns,
    IReadOnlyList<string> RemovedColumns,
    IReadOnlyList<string> TypeFamilyChanges,
    IReadOnlyList<string> RemovedTables,
    IReadOnlyList<string> WideTables);

/// <summary>Перейменування під час імпорту.</summary>
/// <param name="Kind"><c>version</c> або <c>relation</c>.</param>
/// <param name="From">Код у пакеті.</param>
/// <param name="To">Код у базі.</param>
public sealed record TemplateImportRenameDto(string Kind, string From, string To);

/// <summary>Версія наявного шаблону (стан бази для плану).</summary>
/// <param name="Version">Номер.</param>
/// <param name="Status">Стан.</param>
/// <param name="Content">Вміст у формі пакета; <c>null</c> — не читався (не потрібен планові).</param>
public sealed record TemplateImportExistingVersion(
    string Version, TemplateVersionStatus Status, TemplatePackageVersionDto? Content);

/// <summary>Стан бази для плану імпорту.</summary>
/// <param name="TemplateExists">Чи є шаблон із кодом пакета.</param>
/// <param name="Versions">Його версії (вміст — лише опублікованих/застарілих і чернетки з тим самим номером).</param>
/// <param name="Registries">Наявні довідники з кодами з пакета, у формі пакета.</param>
/// <param name="PermitTypes">Наявні типи дозволів із кодами з пакета.</param>
/// <param name="PermitGroups">Наявні групи з кодами з пакета.</param>
/// <param name="UnitCodes">Які коди одиниць із пакета є в каталозі.</param>
/// <param name="MethodologyCodes">Які коди методологій із пакета є.</param>
/// <param name="TakenRelationCodes">Які коди зв'язків із пакета вже зайняті.</param>
/// <param name="OpenDraftPermitTypes">Наявні типи з пакета, що мають відкриту чернетку нової версії.</param>
/// <param name="MethodologyOutputs">
/// Наявні методології прив'язок пакета з кодами, до яких можна прив'язати колонку (D-588); <c>null</c> — прив'язок у пакеті
/// немає. Частина стану, тож і хеша плану: зміна виходів методології між сухим прогоном і записом — <c>409</c>.
/// </param>
public sealed record TemplateImportState(
    bool TemplateExists,
    IReadOnlyList<TemplateImportExistingVersion> Versions,
    IReadOnlyList<TemplatePackageRegistryDto> Registries,
    IReadOnlyList<TemplatePackagePermitTypeDto> PermitTypes,
    IReadOnlyList<TemplatePackagePermitGroupDto> PermitGroups,
    IReadOnlyList<string> UnitCodes,
    IReadOnlyList<string> MethodologyCodes,
    IReadOnlyList<string> TakenRelationCodes,
    IReadOnlyList<string>? OpenDraftPermitTypes = null,
    IReadOnlyList<TemplateImportMethodologyOutputs>? MethodologyOutputs = null);

/// <summary>Коди, до яких можна прив'язати колонку: виходи й видимі формули всіх версій методології.</summary>
/// <param name="Methodology">Код методології.</param>
/// <param name="Outputs">Коди (упорядковані).</param>
public sealed record TemplateImportMethodologyOutputs(string Methodology, IReadOnlyList<string> Outputs);

/// <summary>Результат запису чернетки.</summary>
/// <param name="TemplateId">Шаблон.</param>
/// <param name="TemplateVersionId">Створена чернетка.</param>
/// <param name="Renames">Перейменування під час запису (коди зв'язків).</param>
public sealed record TemplateImportWriteResult(
    int TemplateId, int TemplateVersionId, IReadOnlyList<TemplateImportRenameDto> Renames);

/// <summary>Наявні залежності, яких викликач не має права читати (коди).</summary>
/// <param name="Registries">Довідники.</param>
/// <param name="PermitTypes">Типи дозволів.</param>
/// <param name="PermitGroups">Групи типів дозволів.</param>
public sealed record TemplateImportInaccessible(
    IReadOnlySet<string> Registries,
    IReadOnlySet<string> PermitTypes,
    IReadOnlySet<string> PermitGroups)
{
    /// <summary>Нічого не заборонено.</summary>
    public static TemplateImportInaccessible None { get; } = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Стан без заборонених залежностей (їхній вміст не потрапляє ні у звіт, ні в хеш плану).</summary>
    /// <param name="state">Стан бази.</param>
    public TemplateImportState Strip(TemplateImportState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state with
        {
            Registries = [.. state.Registries.Where(r => !Registries.Contains(r.Code))],
            PermitTypes = [.. state.PermitTypes.Where(t => !PermitTypes.Contains(t.Code))],
            PermitGroups = [.. state.PermitGroups.Where(g => !PermitGroups.Contains(g.Code))],
        };
    }
}
