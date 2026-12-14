// src/Ecr.Application/Calculations/Package/MethodologyScriptPackageDtos.cs
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ecr.Application.Calculations.Package;

// ⚠ XML-коментарі тут навмисно КОРОТКІ: вони потрапляють в опис схем OpenAPI.
// ⛔ Невідомі властивості JSON відхиляються (`JsonUnmappedMemberHandling.Disallow`): тіло імпорту - не місце для
// «зайвих» полів, які сьогодні мовчки ігноруються, а завтра щось означатимуть.
// ⚠ Переліки (вид, рівень, режими) у пакеті - РЯДКИ, а не типи переліків: хибне значення має стати зрозумілим
// блокером у звіті плану, а не відмовою розбору тіла з технічним текстом.

/// <summary>Пакет <c>ecr-methodology-package</c> версії 2: скриптові версії методологій без ідентифікаторів бази.</summary>
/// <param name="Format">Має бути <c>ecr-methodology-package</c>.</param>
/// <param name="Version">Версія формату; тут приймається лише 2.</param>
/// <param name="ExportedAt">Коли вивантажено (UTC).</param>
/// <param name="ProductVersion">Версія продукту, що вивантажив пакет.</param>
/// <param name="Methodologies">Методології, по одній версії кожної.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyScriptPackageDto(
    string? Format,
    int Version,
    DateTime? ExportedAt,
    string? ProductVersion,
    IReadOnlyList<MethodologyScriptPackageItemDto>? Methodologies)
{
    /// <summary>Зауваги експорту (напр. бібліотека, якої пакет не несе).</summary>
    public IReadOnlyList<MethodologyPackageIssueDto>? Warnings { get; init; }
}

/// <summary>Методологія пакета з однією версією.</summary>
/// <param name="Code">Код методології.</param>
/// <param name="Name">Назва мовами каталогу.</param>
/// <param name="Kind"><c>DataDriven</c>, <c>Bespoke</c> або <c>Library</c>.</param>
/// <param name="Group">Група для переліку.</param>
/// <param name="RowActivityFilter">Фільтр активності рядків джерела; не переноситься, лише показується.</param>
/// <param name="IncludedAsLibrary">Додано експортом автоматично як бібліотеку вибраних методологій.</param>
/// <param name="Content">Версія.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyScriptPackageItemDto(
    string? Code,
    IReadOnlyDictionary<string, string>? Name,
    string? Kind,
    string? Group,
    string? RowActivityFilter,
    bool IncludedAsLibrary,
    MethodologyScriptPackageVersionDto? Content);

/// <summary>Версія методології в пакеті.</summary>
/// <param name="Version">Номер версії в джерелі.</param>
/// <param name="Status">Стан у джерелі: <c>Draft</c>, <c>Published</c>, <c>Deprecated</c>.</param>
/// <param name="Level"><c>Configuration</c> або <c>Module</c>.</param>
/// <param name="NumericMode"><c>Legacy</c> або <c>Strict</c>.</param>
/// <param name="CalendarMode"><c>Actual</c>, <c>Fixed365</c> або <c>Fixed360</c>.</param>
/// <param name="TraceLevel"><c>Off</c>, <c>ErrorsOnly</c> або <c>Full</c>.</param>
/// <param name="ScriptText">Текст скрипта.</param>
/// <param name="ScriptHash">SHA-256 тексту (hex); звіряється під час імпорту.</param>
/// <param name="Imports">Коди бібліотек, які імпортує скрипт.</param>
/// <param name="Tests">Тести золотого набору.</param>
/// <param name="NotTransferred">Що версія мала в джерелі, але пакет не переносить.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyScriptPackageVersionDto(
    string? Version,
    string? Status,
    string? Level,
    string? NumericMode,
    string? CalendarMode,
    string? TraceLevel,
    string? ScriptText,
    string? ScriptHash,
    IReadOnlyList<string>? Imports,
    IReadOnlyList<MethodologyScriptPackageTestDto>? Tests,
    MethodologyScriptPackageNotTransferredDto? NotTransferred)
{
    /// <summary>Склад речовин версії (довідник і код запису, у порядку складу); немає - склад визначає текст.</summary>
    public IReadOnlyList<MethodologyScriptPackageSubstanceDto>? Substances { get; init; }
}

/// <summary>Речовина складу версії: запис довідника речовин за кодом, не за Id.</summary>
/// <param name="Registry">Код довідника (наприклад <c>LAND_AIR_SUBSTANCE</c>).</param>
/// <param name="Entry">Код запису (наприклад <c>E333</c>).</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyScriptPackageSubstanceDto(string? Registry, string? Entry);

/// <summary>Тест золотого набору.</summary>
/// <param name="Code">Код тесту.</param>
/// <param name="Input">Вхід (JSON).</param>
/// <param name="Expected">Очікуваний результат (JSON).</param>
/// <param name="Tolerance">Допуск.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyScriptPackageTestDto(string? Code, JsonElement Input, JsonElement Expected, decimal Tolerance);

/// <summary>Лічильники того, що пакет не переносить (прив'язано до шаблонів цієї інсталяції).</summary>
/// <param name="Rules">Правила застосування версії.</param>
/// <param name="RequiredInputs">Обов'язкові вхідні колонки.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyScriptPackageNotTransferredDto(int Rules, int RequiredInputs);

/// <summary>Запит експорту пакета методологій.</summary>
/// <param name="VersionIds">Версії методологій (по одній на методологію).</param>
/// <param name="IncludeLibraries">Додати бібліотеки, які імпортують вибрані скрипти; типово так.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyPackageExportRequest(IReadOnlyList<int>? VersionIds, bool? IncludeLibraries);

/// <summary>Запит імпорту пакета методологій.</summary>
/// <param name="Package">Пакет.</param>
/// <param name="Select">Коди методологій, які імпортувати; <c>null</c> - усі, що можна.</param>
/// <param name="PlanHash">Хеш плану з перевірки; обов'язковий для запису.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MethodologyPackageImportRequest(
    MethodologyScriptPackageDto? Package,
    IReadOnlyList<string>? Select,
    string? PlanHash);

/// <summary>Звіт імпорту пакета методологій: однаковий для перевірки й запису.</summary>
/// <param name="DryRun">Чи була це лише перевірка.</param>
/// <param name="Applied">Чи записано хоч щось.</param>
/// <param name="Outcome"><c>ready</c>, <c>imported</c>, <c>unchanged</c> або <c>blocked</c>.</param>
/// <param name="PlanHash">Хеш плану: запис приймає лише його.</param>
/// <param name="PackageSha256">SHA-256 вмісту пакета.</param>
/// <param name="Items">План по методологіях у порядку запису (бібліотеки першими).</param>
/// <param name="Blockers">Блокери пакета загалом.</param>
/// <param name="Totals">Підсумки.</param>
public sealed record MethodologyPackageImportReportDto(
    bool DryRun,
    bool Applied,
    string Outcome,
    string PlanHash,
    string PackageSha256,
    IReadOnlyList<MethodologyPackageImportItemDto> Items,
    IReadOnlyList<MethodologyPackageIssueDto> Blockers,
    MethodologyPackageImportTotalsDto Totals);

/// <summary>Методологія у звіті імпорту.</summary>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва з пакета.</param>
/// <param name="Kind">Вид із пакета.</param>
/// <param name="Action"><c>createMethodology</c>, <c>addVersion</c>, <c>unchanged</c> або <c>blocked</c>.</param>
/// <param name="Selected">Чи вибрано до запису.</param>
/// <param name="Version">Номер версії, під яким буде створено чернетку.</param>
/// <param name="RequestedVersion">Номер із пакета, якщо його довелося замінити.</param>
/// <param name="SourceStatus">Стан версії в джерелі.</param>
/// <param name="Tests">Скільки тестів золотого набору.</param>
/// <param name="ScriptLines">Скільки рядків у скрипті.</param>
/// <param name="MethodologyId">Ідентифікатор методології; <c>null</c> - ще не створено.</param>
/// <param name="VersionId">Створена або наявна така сама версія.</param>
/// <param name="Blockers">Що не дає імпортувати цю методологію.</param>
/// <param name="Warnings">На що зважити.</param>
public sealed record MethodologyPackageImportItemDto(
    string Code,
    IReadOnlyDictionary<string, string> Name,
    string? Kind,
    string Action,
    bool Selected,
    string? Version,
    string? RequestedVersion,
    string? SourceStatus,
    int Tests,
    int ScriptLines,
    int? MethodologyId,
    int? VersionId,
    IReadOnlyList<MethodologyPackageIssueDto> Blockers,
    IReadOnlyList<MethodologyPackageIssueDto> Warnings);

/// <summary>Рядок звіту: блокер або попередження.</summary>
/// <param name="Code">Стабільний код; текст - ключ каталогу <c>methodologyPackage.issue.&lt;code&gt;</c>.</param>
/// <param name="Params">Параметри тексту.</param>
/// <param name="Detail">Запасний текст англійською.</param>
public sealed record MethodologyPackageIssueDto(
    string Code,
    IReadOnlyDictionary<string, string> Params,
    string Detail);

/// <summary>Підсумки імпорту.</summary>
/// <param name="MethodologiesToCreate">Нових методологій серед вибраних.</param>
/// <param name="VersionsToCreate">Нових чернеток серед вибраних.</param>
/// <param name="Unchanged">Уже є з тим самим вмістом.</param>
/// <param name="Blocked">Не можна імпортувати.</param>
/// <param name="Warnings">Попереджень загалом.</param>
public sealed record MethodologyPackageImportTotalsDto(
    int MethodologiesToCreate,
    int VersionsToCreate,
    int Unchanged,
    int Blocked,
    int Warnings);
