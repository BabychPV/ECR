using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>Звіт переносу документа на нову версію шаблону (ФВ-7.5).</summary>
/// <param name="DocumentId">Документ, з якого відкрили перенос.</param>
/// <param name="ProjectId">Його проєкт — версія живе на проєкті, тож переносяться всі його документи.</param>
/// <param name="DocumentCount">Скільки документів проєкту переноситься.</param>
/// <param name="FromVersionId">Поточна версія.</param>
/// <param name="FromVersion">Її номер.</param>
/// <param name="ToVersionId">Цільова версія.</param>
/// <param name="ToVersion">Її номер.</param>
/// <param name="Mode">Режим.</param>
/// <param name="DryRun">Сухий прогін: нічого не змінено.</param>
/// <param name="Applied">Перенос виконано.</param>
/// <param name="CanApply">Режим дозволяє перенос.</param>
/// <param name="Refusals">Причини відмови: <c>structural</c>, <c>dataLoss</c>, <c>guardedWithData</c>, <c>sheetsLocked</c>, <c>projectArchived</c>.</param>
/// <param name="TransferredValues">Скільки введених значень переїде.</param>
/// <param name="LostValues">Скільки введених значень зникло б.</param>
/// <param name="GuardedValues">Скільки введених значень змінили б тлумачення.</param>
/// <param name="LockedSheets">Скільки пар «аркуш × період» подано або затверджено (усього в проєкті).</param>
/// <param name="Items">Відмінності версій, спершу ті, що зачіпають дані.</param>
/// <param name="ItemsTruncated">Перелік обрізано стелею <see cref="MigrateDocumentVersionHandler.MaxItems"/>.</param>
/// <param name="BlockedGrantCount">
/// Скільки грантів на ресурсах (аркуш/таблиця/колонка) вихідної версії не мають відповідника за кодом у новій і
/// через це блокують перенос; <c>null</c>, коли таких немає. ⛔ Лише кількість — які саме ресурси й ролі, не
/// розкривається, доки перелік не фільтрується через AccessProfile.
/// </param>
/// <param name="MappingsRemapped">
/// D-1 RC20: скільки мапінгів збору (<c>ext.EntityFieldMap</c>) на колонки вихідної версії переїде на колонки-
/// відповідники цільової (за кодами аркуш/таблиця/колонка) — у сухому прогоні «буде», у застосованому — «перенесено».
/// Призупинені мапінги переносяться теж (щоб відновлення не писало в колонку старої версії).
/// </param>
/// <param name="MappingsUnmapped">
/// D-1 RC20: скільки АКТИВНИХ мапінгів збору адресують колонку, якої в цільовій версії немає. Такий мапінг після
/// переносу «успішно» збирав би точки й нічого не писав, тому перенос відмовляє (<c>mappingsNotMapped</c>), доки
/// мапінг не призупинено. Призупинені без відповідника не рахуються: вони нічого не пишуть.
/// </param>
/// <param name="OtherProjectsOnSourceVersion">
/// D-1b P3: скільки ІНШИХ проєктів лишається на вихідній версії шаблону. Мапінги збору, подій і вікон глобальні
/// (одна ціль): після цього переносу вони вказують на нову версію, і ті проєкти не збираються, доки їх не перенесено.
/// ⛔ Лише кількість, без переліку проєктів.
/// </param>
/// <param name="OtherDocumentsOnSourceVersion">D-1b P3: скільки документів у цих проєктах.</param>
/// <param name="MappingsUnmappedKeys">
/// До 10 (<c>MaxMappingKeysListed</c>) ключів: <c>SHEET.TABLE.COLUMN</c> колонки вихідної версії для мапінгу збору,
/// <c>events SHEET.TABLE</c> для мапінгу подій і <c>window SHEET.TABLE.COLUMN</c> для прив'язки вікна (D-1b).
/// ⛔ Лише шлях у шаблоні (його й так показує звіт відмінностей): джерело, сутність і поле джерела не розкриваються.
/// </param>
/// <param name="LockedSheetsCarried">
/// LP-32: скільки поданих/затверджених пар «аркуш × період» перенесено БЕЗ змін — план їх не зачіпає: статус, значення
/// й журнал погодження лишаються. Числа затверджених не перераховуються до повернення в роботу, розрахункові числа поданих - перераховуються.
/// </param>
/// <param name="LockedSheetsAffected">
/// LP-32: скільки поданих/затверджених пар «аркуш × період» зачіпав би перенос (звуження/втрата, видалене, нові
/// рядки фіксованої таблиці, зміна коду, зміна типу). Більше нуля — відмова <c>sheetsLocked</c> (<c>409 ECR-DOC-0409</c>).
/// </param>
/// <param name="LockedSheetItems">
/// LP-32: перелік поданих/затверджених пар (спершу зачеплені), не більше <c>MaxLockedItems</c>; <c>null</c> — таких
/// аркушів немає. ⛔ Без імен користувачів і значень — лише код аркуша, період, статус.
/// </param>
/// <param name="LockedSheetItemsTruncated">LP-32: перелік <paramref name="LockedSheetItems"/> обрізано стелею.</param>
/// <param name="GuardedOverwritable">
/// ACC-OW: скільки з <paramref name="GuardedValues"/> лежить у комірках, на які цільова версія кладе НОВУ комірочну
/// формулу (<c>CellFormula</c>, WW-02): це похідні підсумки, які після переносу замінить перерахунок. Лише їх (і
/// лише їх) дозволяє перезаписати прапор <c>acceptGuardedOverwrite</c>; решта <c>guardedWithData</c> (звуження,
/// зміна типу, одиниці, довідника, обов'язковості, режиму рядків) прапором НЕ знімається. Рахується завжди (також
/// без прапора), щоб діалог показав кількість ДО згоди.
/// </param>
/// <param name="GuardedOverwriteAccepted">Запит ніс <c>acceptGuardedOverwrite = true</c>.</param>
/// <param name="GuardedOverwrittenItems">
/// Перелік комірок шаблону, значення яких перезапише формула (за зростанням шляху), не більше
/// <c>MaxGuardedOverwriteItems</c>; <c>null</c> — таких немає. ⛔ Без значень: лише адреса комірки й кількість
/// введених значень у ній (по всіх документах і періодах проєкту).
/// </param>
/// <param name="GuardedOverwrittenItemsTruncated">ACC-OW: перелік обрізано стелею.</param>
/// <param name="LookupRemapReport">
/// Звіт мап Lookup по цілях запиту (<c>lookupRemaps</c>); <c>null</c> — мап у запиті не було. ⛔ Лише id записів і
/// кількості. Причина відмови <c>lookupValuesNotMapped</c> з'являється в <c>Refusals</c>, коли є значення без
/// придатного відповідника.
/// </param>
/// <param name="LookupRemapped">Скільки значень шапки переїде (сухий прогін) або переїхало; <c>null</c> — мап не було.</param>
/// <param name="LockedDocumentCount">
/// Скільки документів із поданими/затвердженими аркушами мають значення шапки, яке перепише мапа Lookup; <c>null</c> —
/// мап не було. Більше нуля без <c>allowLockedDocuments</c> — відмова <c>lookupLockedDocuments</c> (<c>ECR-SCHM-0422</c>).
/// ⛔ Лише кількість.
/// </param>
/// <param name="LostFormulaOverrides">
/// ✎ D-461: скільки ручних значень замість формул НЕ переїде як ручні (формула цільової версії ручного значення не
/// дозволяє або колонки немає): комірки знову рахує формула, журнал — FormulaRestored. Перенос не блокує; пункти
/// звіту — Kind OverrideLost. null — таких немає.
/// </param>
/// <param name="Range">RPT-STABLE Part B: обсяг переносу, як у запиті (<c>WholeProject</c> / <c>FromMonth</c>).</param>
/// <param name="FromPeriodKey">Запитаний період X (<c>FromMonth</c>); <c>null</c> для <c>WholeProject</c>.</param>
/// <param name="EffectiveFromPeriodKey">
/// Період, з якого перенос реально діє: для <c>FromMonth</c> збігається з X, окрім випадку «рік-сімейство Q-17» —
/// тоді січень року X (див. <paramref name="Warnings"/>); для <c>WholeProject</c> — перший період проєкту; <c>null</c>,
/// якщо в проєкті ще немає періодів.
/// </param>
/// <param name="Warnings">
/// Попередження (не відмови): <c>effectiveFromShiftedToJanuary</c> (ключ <c>documents.migrateWarnEffectiveFromJanuary</c>,
/// параметри <c>requested</c>, <c>effective</c>); ✎ B2 L2: <c>headerFieldsLostForAllPeriods</c> (ключ
/// <c>documents.migrateWarnHeaderFieldsLost</c>) — поля шапки, яких немає в новій версії, втратять значення для ВСІХ
/// періодів, і до X теж; <c>null</c> — немає.
/// F183: <c>typedNumbersNotRecognised</c> (<c>documents.migrateWarnTypedNotRecognised</c>) - the items of the kind <c>TypedNotRecognised</c> name columns
/// with typed numbers that a later load of a source may replace.
/// </param>
/// <param name="LockedOverridesLost">
/// ✎ V-7 (рішення PO 11.11): скільки ручних значень замість формул (D-461), яких формула цільової версії не дозволяє,
/// лежить на ПОДАНИХ або ЗАТВЕРДЖЕНИХ аркушах. Більше нуля — відмова <c>lockedOverridesLost</c> (<c>409 ECR-DOC-0409</c>,
/// <c>migrateLockedOverrides</c>), доки аркуші не повернуть у роботу. <c>null</c> — таких немає.
/// </param>
/// <param name="LockedOverrideItems">
/// ✎ V-7: ці подані/затверджені пари «аркуш × період» (<see cref="LockedSheetItem.Affected"/> = <c>true</c>), не більше
/// <c>MaxLockedItems</c>; <c>null</c> — таких немає. ⛔ Лише коди аркушів, періоди й статуси.
/// </param>
/// <param name="MonthTransferredValues">
/// ✎ LAND-YEAR L3: скільки з <paramref name="TransferredValues"/> переїде (переїхало) з немісячних колонок «копії на
/// місяць» у місячні колонки річної версії (<c>C</c> періоду з місяцем m → <c>C_Mmm</c>). <c>null</c> — перенос не
/// змінює розкладку «копія на місяць» → «рік, місяці в колонках».
/// </param>
/// <param name="RecomputedValues">
/// ✎ LAND-YEAR L3: скільки значень обчислюваних колонок, яких річна версія не має (селектори «поточного місяця»), не
/// переїде, а буде перераховано (не втрата). <c>null</c> — як для <paramref name="MonthTransferredValues"/>.
/// </param>
/// <param name="MonthColumnsUnmapped">
/// ✎ LAND-YEAR L3: шляхи <c>SHEET.TABLE.COLUMN</c> немісячних колонок зі значеннями без повного набору місячних цілей
/// у річній версії (причина <c>dataLoss</c>), не більше <c>MaxItems</c>; <c>null</c> — таких немає.
/// </param>
/// <param name="NonMonthCopiedToAnchor">
/// ✎ LAND-YEAR L3 (B-static): скільки введених значень немісячних колонок якір року (найменший період року в календарі
/// проєкту — його показує річний перегляд) дістане (дістав) з НАЙПІЗНІШОГО місяця, бо в якорі їх немає. Значення якоря
/// не перезаписується ніколи. <c>null</c> — перенос не є переходом на рік.
/// </param>
/// <param name="NonMonthConflicts">
/// ✎ LAND-YEAR L3 (B-static): комірки немісячних колонок, де якір порожній, а місяці року мають РІЗНІ значення —
/// причина відмови <c>nonMonthConflict</c> (система не вибирає мовчки). Не більше <c>MaxItems</c>; <c>null</c> — таких немає.
/// </param>
/// <param name="NonMonthConflictsTruncated">Перелік <paramref name="NonMonthConflicts"/> обрізано стелею; <c>null</c> — переліку немає.</param>
/// <param name="NonMonthAnchorRowsCreated">
/// ✎ LAND-YEAR L3 (B-static): скільки рядків створить (створив) перенос у якорі року, бо якорю бракувало рядка (а то й
/// екземпляра таблиці) для немісячного значення: рядок береться з найпізнішого місяця (<c>RowKey</c>, опис рядка,
/// порядок). <c>null</c> — перенос не є переходом на рік.
/// </param>
/// <param name="AnchorInstancesCreated">
/// ✎ LAND-YEAR L3 (a′): скільки екземплярів таблиць цільової версії перенос створить (створив) у якорі року — УСІ відсутні
/// (оригінал і копії аркушів складу документа, з фіксованими рядками), щоб перерахунок року одразу після переносу їх
/// заповнив, а річний перегляд їх показав без попереднього відкриття аркуша. <c>null</c> — перенос не є переходом на рік.
/// </param>
/// <param name="NonMonthSkippedArchived">
/// ⛔ B69 «архів незмінний»: скільки ДОКУМЕНТІВ (× рік) крок якоря пропустив, бо їхній якір заархівовано (немає жодного
/// гарячого екземпляра в якорі, є архівні): у них нічого не створюється й не копіюється — пропуск, не відмова. Рахуються
/// лише документи, у яких крок мав джерело (екземпляри пізніших місяців року). <c>null</c> — перенос не є переходом на рік.
/// </param>
public sealed record DocumentVersionMigrationDto(
    long DocumentId,
    int ProjectId,
    int DocumentCount,
    int FromVersionId,
    string FromVersion,
    int ToVersionId,
    string ToVersion,
    VersionMigrationMode Mode,
    bool DryRun,
    bool Applied,
    bool CanApply,
    IReadOnlyList<string> Refusals,
    long TransferredValues,
    long LostValues,
    long GuardedValues,
    int LockedSheets,
    IReadOnlyList<VersionMigrationItem> Items,
    bool ItemsTruncated,
    int? BlockedGrantCount = null,
    int MappingsRemapped = 0,
    int MappingsUnmapped = 0,
    IReadOnlyList<string>? MappingsUnmappedKeys = null,
    int OtherProjectsOnSourceVersion = 0,
    int OtherDocumentsOnSourceVersion = 0,
    int LockedSheetsCarried = 0,
    int LockedSheetsAffected = 0,
    IReadOnlyList<LockedSheetItem>? LockedSheetItems = null,
    bool LockedSheetItemsTruncated = false,
    long? GuardedOverwritable = null,
    bool? GuardedOverwriteAccepted = null,
    IReadOnlyList<GuardedOverwriteItem>? GuardedOverwrittenItems = null,
    bool? GuardedOverwrittenItemsTruncated = null,
    IReadOnlyList<LookupRemapReportItem>? LookupRemapReport = null,
    long? LookupRemapped = null,
    int? LockedDocumentCount = null,
    long? LostFormulaOverrides = null,
    VersionMigrationRange? Range = null,
    int? FromPeriodKey = null,
    int? EffectiveFromPeriodKey = null,
    IReadOnlyList<VersionMigrationWarning>? Warnings = null,
    int? LockedOverridesLost = null,
    IReadOnlyList<LockedSheetItem>? LockedOverrideItems = null,
    long? MonthTransferredValues = null,
    long? RecomputedValues = null,
    IReadOnlyList<string>? MonthColumnsUnmapped = null,
    long? NonMonthCopiedToAnchor = null,
    IReadOnlyList<NonMonthConflictItem>? NonMonthConflicts = null,
    bool? NonMonthConflictsTruncated = null,
    long? NonMonthAnchorRowsCreated = null,
    long? AnchorInstancesCreated = null,
    long? NonMonthSkippedArchived = null)
{
    /// <summary>
    /// How many submitted or approved sheets (each month of it) hold the manual values that would go; <c>lockedOverrideItems</c> names not more than
    /// <c>MaxLockedItems</c> of them. <c>null</c> - none.
    /// </summary>
    public int? LockedOverrideSheets { get; init; }

    /// <summary>
    /// F183: every column of the kind <c>TypedNotRecognised</c>, "old → new" where the move changes its codes. <see cref="Items"/> has a limit, and others
    /// come first in it; the result of the job and the journal need all of them. Not a part of the answer of the API.
    /// </summary>
    internal IReadOnlyList<string>? TypedColumns { get; init; }

    /// <summary>
    /// F268, only in a check: approved sheets with the months that may be marked as out of date after the move; the numbers in them stay. Not more than
    /// <c>MaxLockedItems</c>, and only what the reader sees. <c>null</c> - none.
    /// </summary>
    public IReadOnlyList<ApprovedMarkItem>? ApprovedMarks { get; init; }

    /// <summary>How many approved months of sheets there are in all, also those the list does not have. <c>null</c> - none.</summary>
    public int? ApprovedMarkMonths { get; init; }

    /// <summary>All of them; the report for a reader is made of it. Not a part of the answer of the API.</summary>
    internal IReadOnlyList<ApprovedMonthToMark>? MonthsToMark { get; init; }

    /// <summary>B09: paused mappings of the sources whose column the new version does not have: they refuse nothing. For the result of the job.</summary>
    internal int PausedMappingsLeft { get; init; }
}

/// <summary>Approved months of a sheet that a move may mark as out of date (F268).</summary>
/// <param name="DocumentId">Document: one that moves, or one of the project that reads it.</param>
/// <param name="SheetCode">Sheet; a copy has its number: <c>GAS (2)</c>.</param>
/// <param name="PeriodKeys">Months in ascending order.</param>
public sealed record ApprovedMarkItem(long DocumentId, string SheetCode, IReadOnlyList<int> PeriodKeys);

/// <summary>
/// ✎ LAND-YEAR L3 (B-static): комірка немісячної колонки, у якої якір року порожній, а місяці року не згодні
/// (причина відмови <c>nonMonthConflict</c>). Коди — цільової (річної) версії.
/// </summary>
/// <param name="DocumentId">Документ проєкту.</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="Values">Значення по місяцях за зростанням періоду.</param>
public sealed record NonMonthConflictItem(
    long DocumentId, string SheetCode, string TableCode, string RowKey, string ColumnCode,
    IReadOnlyList<NonMonthConflictValue> Values);

/// <summary>Значення комірки в одному місяці (✎ LAND-YEAR L3, <see cref="NonMonthConflictItem"/>).</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Value">Значення текстом (число — інваріантною культурою, дата — ISO 8601, запис довідника — <c>#id</c>).</param>
public sealed record NonMonthConflictValue(int PeriodKey, string? Value)
{
    /// <summary>The entry of a registry behind the text. For the server: the reader gets its name, or nothing of a registry closed for them.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? RegistryEntryId { get; init; }
}

/// <summary>Комірка, значення якої перезапише нова комірочна формула (ACC-OW).</summary>
/// <param name="SheetCode">Код аркуша вихідної версії.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="Values">Скільки непорожніх значень у цій комірці по документах і періодах проєкту.</param>
public sealed record GuardedOverwriteItem(
    string SheetCode, string TableCode, string RowKey, string ColumnCode, long Values);

/// <summary>Подана або затверджена пара «аркуш × період» у звіті переносу (LP-32).</summary>
/// <param name="DocumentId">Документ проєкту.</param>
/// <param name="SheetCode">Sheet code of the source version; a copy of the sheet has its number: <c>GAS (2)</c>.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status"><c>Submitted</c> або <c>Approved</c>.</param>
/// <param name="Affected"><c>true</c> — перенос зачепив би цей аркуш (відмова); <c>false</c> — переноситься без змін.</param>
public sealed record LockedSheetItem(long DocumentId, string SheetCode, int PeriodKey, string Status, bool Affected);

/// <summary>Куди можна перенести документ: поточна версія й опубліковані версії того самого шаблону.</summary>
/// <param name="ProjectId">Проєкт документа — переноситься весь.</param>
/// <param name="CurrentVersionId">Поточна версія проєкту.</param>
/// <param name="CurrentVersion">Її номер.</param>
/// <param name="Targets">Опубліковані версії того самого шаблону, крім поточної, від новішої.</param>
/// <param name="FromMonthEnabled">
/// RPT-STABLE Part B: чи доступний перенос «з місяця» (прапор <c>Documents:VersionMigration:FromMonthEnabled</c>,
/// типово <c>false</c>); <c>false</c> - діалог показує лише «увесь проєкт».
/// </param>
public sealed record DocumentVersionMigrationTargetsDto(
    int ProjectId,
    int CurrentVersionId,
    string CurrentVersion,
    IReadOnlyList<TemplateVersionSummary> Targets,
    bool FromMonthEnabled = false);

/// <summary>
/// Перенос документа на нову версію шаблону — явна операція з попереднім
/// переглядом наслідків (ФВ-7.5).
/// </summary>
/// <remarks>
/// ⛔ Версія шаблону живе на ПРОЄКТІ (<c>Project.TemplateVersionId</c>): її
/// беруть усі шляхи читання — таблиці, права, збір, звіти. Документ, чия
/// версія розійшлася з версією проєкту, відкривається без аркушів (V-11).
/// Тому перенос, відкритий із документа, переносить УСІ документи його
/// проєкту однією транзакцією, і звіт це прямо каже (<c>DocumentCount</c>).
/// ✎ B74 P3 (D-576, рішення людини 13.11): проєкт має кілька шаблонів — версія живе на ПАРІ (проєкт, шаблон документа).
/// Нова версія шаблону переносить разом усі документи ЦЬОГО шаблону в проєкті; інші шаблони проєкту незалежні
/// (їхні документи, версія пари й шкала не змінюються). <c>Project.TemplateVersionId</c> оновлюється лише для основного.
///
/// ⚠ Відповідність — за кодами, як у <c>DiffTemplateVersionsHandler</c>:
/// ідентифікатори в кожної версії свої.
///
/// ⚠ Право — <c>Template.Edit</c> І грант <c>Manage</c> на проєкт (L1-08, HU-11 Q3=A), як на редагування шаблону: перенос міняє
/// те, за якою структурою живуть дані, а не самі дані одного користувача.
/// Невидимий документ — той самий <c>404</c>, що й неіснуючий.
/// </remarks>
public sealed class MigrateDocumentVersionHandler(
    IDocumentVersionMigrationStore store,
    IPeriodStore periods,
    ITemplateVersionStore templates,
    IRepository<TemplateVersion, int> versions,
    IMetadataCache metadata,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAccessProfileInvalidator profileCache,
    ISheetEditGate structureGate,
    IBackgroundJobScheduler jobs,
    IRegistryStore registries,
    Microsoft.Extensions.Logging.ILogger<MigrateDocumentVersionHandler> log,

    // ⛔ PRMG: ціль Lookup-поля може бути ГРУПОЮ типів дозволів; порівняння цілі - лише через `LookupTargetMatcher`.
    // `null` (прямий конструктор у тестах) - груп немає.
    Permits.Groups.ILookupTargetResolver? groups = null,

    // ✎ D-461: ручні значення замість формул — переїжджають, лише коли цільова формула дозволяє ручне значення.
    // `null` (прямий конструктор у тестах) — ручних значень немає.
    IFormulaOverrideStore? formulaOverrides = null,

    // ✎ RPT-STABLE Part B: шкала версій проєкту. `null` (прямий конструктор у тестах) - шкали немає: перенос усього проєкту.
    IProjectVersionTimeline? timeline = null,

    // ✎ RPT-STABLE Part B: прапор «з місяця». `null` (прямий конструктор у тестах) - вимкнено, як і типова конфігурація.
    VersionMigrationOptions? migrationOptions = null,

    // ✎ V-5: нові аліаси колонок (cfg.ColumnRename) діють у стабільних вʼюхах SSRS лише після генерації — її ставить
    // фонова задача ReportViewsTask; стан картки `reportviews` («оновлюються», збій постановки). `null` - картки немає.
    IReportViewStatus? reportViewStatus = null,

    // ✎ P-1123-4: каталог одиниць - лише для заяв перепідписання одиниць у мапі переносу. `null` (прямий конструктор у
    // тестах) - заява відхиляється (migrateRenameMapInvalid), без неї нічого не змінюється.
    IUnitCatalog? units = null,

    // fx-migration-rowchange-audit: the recalculation of documents whose rows the migration removed, added or restored.
    // `null` (direct constructor in tests) - nothing is queued for rows.
    ICalculationTrigger? calculation = null,

    // fx-binding-change-marks-months: what is bound before and after the move, and whether it changed while the data was moved. `null`
    // (direct constructor in tests) - not compared.
    ICalculationBindingStore? bindings = null,

    // The mark "out of date" of the months the migration queues, in its own transaction. `null` (direct constructor in tests) -
    // nothing is marked beyond the row journal.
    IUnlockedMonthRecalculation? unlocked = null,

    // integ-recalc-self-heal (A1): the post-migration recalculation as an intent in T2 (both or neither); `null` (direct
    // constructor in tests) — the old after-commit enqueue.
    IRecalcOutbox? recalcOutbox = null,

    // Which methodologies read which tables, for the shared columns a move would change. `null` (direct constructor in tests) - none.
    IScriptRuntimeStore? scripts = null,

    // F190: the marks on typed numbers in cells only the new version binds. `null` (direct constructor in tests) - none.
    IFieldMapConversionStore? humanCells = null,

    // F187: the kept path of the project through the versions. `null` (direct constructor in tests) - none is kept.
    IProjectVersionPath? versionPath = null,

    // F268: names the approved months a move marks. `null` (the constructor called in a test) - none is named.
    IApprovedMarkForecast? approvedMarks = null,

    // F342: the PI bindings of cells go along with their columns. `null` (direct constructor in tests) - they stay on the old version.
    CellBindingCarry? piCells = null)
{
    private readonly bool _fromMonthEnabled = migrationOptions?.FromMonthEnabled ?? false;

    /// <summary>Відмова, коли запит просить «з місяця», а прапор вимкнено (до B2).</summary>
    private void EnsureRangeAllowed()
    {
        if (Range == VersionMigrationRange.FromMonth && !_fromMonthEnabled)
        {
            throw RangeError(
                "err.ECR-SCHM-0422.migrateFromMonthDisabled",
                $"Перенос «з місяця» вимкнено ({VersionMigrationOptions.FromMonthEnabledKey} = false): доступний лише перенос усього проєкту.");
        }
    }

    /// <summary>
    /// Скільки активна (<c>Running</c>) задача переносу може не оновлюватися, щоб ще вважатися
    /// живою: залишок від краху процесу не мусить назавжди блокувати новий перенос проєкту.
    /// </summary>
    /// <remarks>
    /// 15 хв: задача оновлює рядок стану на кожній стадії/пачці (≥ раз на секунду), а найдовша одинична
    /// команда обмежена 3600 с (<c>CommandTimeout</c>); оренда черги подовжується кожні 30 с.
    /// </remarks>
    public static readonly TimeSpan ActiveJobStaleAfter = TimeSpan.FromMinutes(15);

    /// <summary>Скільки останніх активних задач переглядає пошук уже поставленого переносу проєкту.</summary>
    private const int ActiveJobScanLimit = 200;

    /// <summary>Стеля переліку користувачів для скидання кешу профілів; більше — скидається весь кеш.</summary>
    public const int MaxInvalidatedUsers = 100_000;

    /// <summary>Право операції.</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Подія журналу безпеки.</summary>
    public const string EventType = "DocumentVersionMigrated";

    /// <summary>Подія журналу безпеки: перенос розпочато (маркер "міграція в процесі" зафіксовано).</summary>
    public const string StartedEventType = "DocumentVersionMigrationStarted";

    /// <summary>
    /// Від скількох значень, що переносяться, обов'язкове <see cref="BackupConfirmation"/> (рішення людини 21.10, варіант «б»:
    /// лише для великих проєктів). Змінюється одним числом; <c>0</c> — вимагати завжди.
    /// </summary>
    public static long BackupConfirmationThreshold { get; set; } = DefaultBackupConfirmationThreshold;

    /// <summary>Типовий поріг обов'язковості підтвердження бекапу, значень.</summary>
    public const long DefaultBackupConfirmationThreshold = 500_000;

    /// <summary>
    /// Підтвердження резервної копії (шлях і/або час) із запиту. Виставляє той, хто викликає (контролер / фонова задача) ДО
    /// виклику; не параметр перевантажень, щоб не множити їх (тести й інші виклики незмінні).
    /// </summary>
    public string? BackupConfirmation { get; set; }

    /// <summary>
    /// RPT-STABLE Part B: обсяг переносу (увесь проєкт / з місяця). Виставляє той, хто викликає (контролер / фонова задача)
    /// ДО виклику — тим самим прийомом, що й <see cref="BackupConfirmation"/>, щоб не множити перевантаження.
    /// </summary>
    public VersionMigrationRange Range { get; set; } = VersionMigrationRange.WholeProject;

    /// <summary>Запитаний період X для <see cref="VersionMigrationRange.FromMonth"/>.</summary>
    public int? FromPeriodKey { get; set; }

    /// <summary>Подія журналу безпеки: значення Lookup шапки документа перенесено на запис нового довідника.</summary>
    public const string LookupRemapEventType = "DocumentHeaderLookupRemapped";

    /// <summary>Стеля переліку відмінностей у звіті.</summary>
    public const int MaxItems = 500;

    /// <summary>F342: how many of the cells without a PI source the journal of the move names.</summary>
    private const int MaxPiCellsKept = 50;

    /// <summary>LP-32: стеля переліку поданих/затверджених пар у звіті й у тілі <c>409</c>.</summary>
    public const int MaxLockedItems = 200;

    /// <summary>ACC-OW: стеля переліку комірок, значення яких перезапише формула (<c>guardedOverwrittenItems</c>).</summary>
    public const int MaxGuardedOverwriteItems = 200;

    /// <summary>Скільки ключів методологій на чужі колонки називає відмова (<c>methodologyKeys</c>).</summary>
    public const int MaxMethodologyKeysListed = 20;

    /// <summary>Скільки колонок із мапінгами без відповідника називає звіт (<c>mappingsUnmappedKeys</c>).</summary>
    public const int MaxMappingKeysListed = 10;

    /// <summary>
    /// ⛔ L1-08 (HU-11 Q3=A): перенос міняє структуру ВСІХ документів проєкту, тож потрібен грант
    /// <c>Manage</c> на проєкт (раніше досить було Read + глобального <c>Template.Edit</c>). Діє і на
    /// сухий прогін, і на перелік цілей. Документ уже видимий — відмова нічого не розкриває.
    /// </summary>
    private static void RequireProjectManage(AccessProfile profile, int projectId)
    {
        // ✎ P-1129-ACCESS (3b, дизайн 10-v2.11): перенос (і сухий прогін, що називає документи/комірки) зачіпає документи
        // всіх власників — у режимі власника лише з Document.ViewAll. Legacy — як було.
        if ((profile.IsOwnerScoped(projectId) && !profile.SeesDocumentsOf(projectId))
            || profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403",
                $"Немає гранта Manage на проєкт {projectId}, документи якого переніс би на іншу версію шаблону.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Будує звіт і, якщо це не сухий прогін, переносить.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Документа (або цільової версії) немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-TMPL-0422</c> — ціль не є опублікованою іншою версією того самого шаблону;
    /// <c>ECR-SCHM-0422</c> — режим не має стратегії для таких змін (втрата даних,
    /// змінене тлумачення значень, структура в режимі <c>Presentation</c>).
    /// </exception>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>ECR-DOC-0409</c> — перенос зачепив би подані чи затверджені аркуші (LP-32; решта поданих переноситься без
    /// змін), або проєкт архівовано.
    /// </exception>
    public Task<DocumentVersionMigrationDto> HandleAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode, bool dryRun, CancellationToken ct)
        => HandleAsync(documentId, targetVersionId, mode, dryRun, renames: null, ct);

    /// <summary>Будує звіт і, якщо це не сухий прогін, переносить — з мапою перейменувань таблиць/колонок.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="renames">
    /// Мапа «було → стало» кодів таблиць (і колонок) для структури, перейменованої в цільовій версії; <c>null</c> —
    /// без мапи. Діє лише там, де відповідника за кодом немає; суперечність мапи парі версій — <c>renameConflict</c>.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// Також <c>ECR-SCHM-0422</c> (<c>migrateRenameMapInvalid</c>) — зламана форма мапи.
    /// </exception>
    public Task<DocumentVersionMigrationDto> HandleAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode, bool dryRun,
        IReadOnlyList<VersionMigrationTableRename>? renames, CancellationToken ct)
        => HandleAsync(documentId, targetVersionId, mode, dryRun, renames, acceptGuardedOverwrite: false, ct);

    /// <summary>
    /// Будує звіт і, якщо це не сухий прогін, переносить — з мапою перейменувань і згодою на перезапис похідних
    /// значень (ACC-OW).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">
    /// <c>true</c> — не відмовляти <c>guardedWithData</c> там, де «змінене тлумачення» — це ЛИШЕ нова комірочна
    /// формула на комірці з уже введеним значенням (<c>CellFormula</c>): значення переїздить, а перерахунок після
    /// переносу замінює його результатом формули. Інші класи guarded і подані/затверджені аркуші прапор не знімає.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentVersionMigrationDto> HandleAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode, bool dryRun,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite, CancellationToken ct)
        => HandleAsync(documentId, targetVersionId, mode, dryRun, renames, acceptGuardedOverwrite, lookupRemaps: null, ct);

    /// <summary>
    /// Будує звіт і, якщо це не сухий прогін, переносить — з мапою перейменувань, згодою на перезапис похідних
    /// значень і мапою записів Lookup шапки («було → стало» для поля, довідник якого змінився).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода на перезапис похідних значень.</param>
    /// <param name="lookupRemaps">
    /// Мапи записів Lookup по полях шапки; <c>null</c> — без мап (поведінка й SQL як раніше). Мапа діє лише там,
    /// де довідник поля між версіями змінився; повна мапа знімає з цього поля <c>guardedWithData</c>.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// Також <c>ECR-SCHM-0422</c>: <c>migrateLookupRemapInvalid</c> (форма або зміст мапи),
    /// <c>migrateLookupNotMapped</c> (є значення без придатного відповідника; нічого не записано).
    /// </exception>
    public Task<DocumentVersionMigrationDto> HandleAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode, bool dryRun,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, CancellationToken ct)
        => HandleAsync(
            documentId, targetVersionId, mode, dryRun, renames, acceptGuardedOverwrite, lookupRemaps,
            allowLockedDocuments: false, ct);

    /// <summary>
    /// Те саме, що попередній виклик, і з явною згодою мігрувати шапку закритих документів (<c>allowLockedDocuments</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода на перезапис похідних значень.</param>
    /// <param name="lookupRemaps">Мапи записів Lookup шапки; <c>null</c> — без мап.</param>
    /// <param name="allowLockedDocuments">
    /// <c>true</c> — дозволити переписати значення Lookup у шапці документів, що мають подані/затверджені аркуші.
    /// Без прапора такі документи — відмова <c>ECR-SCHM-0422</c> (<c>migrateLookupLockedDocuments</c>); сухий прогін
    /// показує їх кількість (<c>lockedDocumentCount</c>) завжди.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<DocumentVersionMigrationDto> HandleAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode, bool dryRun,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, bool allowLockedDocuments, CancellationToken ct)
    {
        var request = await ResolveAsync(documentId, targetVersionId, tolerateSame: false, ct).ConfigureAwait(false);
        VersionMigrationRenames.Validate(renames);
        VersionMigrationLookupRemaps.Validate(lookupRemaps);
        EnsureRangeAllowed();

        if (dryRun)
        {
            var planned = await PlanAsync(
                documentId, request.ProjectId, request.SourceVersionId, request.Target, mode, request.Archived,
                dryRun: true, renames, acceptGuardedOverwrite, lookupRemaps, allowLockedDocuments, ct, reader: request.Profile).ConfigureAwait(false);
            return (await SeenByAsync(request.Profile, planned.Dto, planned.DifferenceColumns, ct).ConfigureAwait(false)).Dto;
        }

        // Синхронний шлях без приймача прогресу завжди дає звіт (збіг версій там — виняток, не "вже перенесено").
        var applied = await ApplyAsync(
                request, documentId, mode, renames, acceptGuardedOverwrite, lookupRemaps, allowLockedDocuments,
                onProgress: null, ct)
            .ConfigureAwait(false);
        return (await SeenByAsync(request.Profile, applied!, [], ct).ConfigureAwait(false)).Dto;
    }

    /// <summary>
    /// Ставить перенос у ЧЕРГУ (фон) і повертає ідентифікатор задачі (D-2 RC15B).
    /// </summary>
    /// <param name="documentId">Документ, з якого відкрили перенос.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Ідентифікатор задачі. Повторна постановка того самого автора, поки перенос проєкту ще йде, повертає
    /// ТОЙ САМИЙ ідентифікатор і другого переносу не ставить.
    /// </returns>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-JOB-0409</c> — перенос цього проєкту вже йде за вказівкою ІНШОЇ людини (її задачу автор не бачить).
    /// </exception>
    /// <remarks>
    /// ⛔ Ті самі швидкі перевірки, що й у синхронного шляху: право <c>Template.Edit</c>, видимість документа
    /// (невидимий — той самий <c>404</c>), грант <c>Manage</c> на проєкт, ціль, архівний проєкт. Це швидка
    /// відмова заради людини; ПЛАН (відмови за даними) задача перераховує сама під блоком проєкту — він
    /// на мільйонах значень іде десятки секунд, і тримати заради нього HTTP-запит означало б ту саму
    /// проблему, яку фон розв'язує. Для нього є сухий прогін, який діалог показує людині перед переносом.
    /// <para>
    /// ⚠ Ціль задачі — ПРОЄКТ (<c>migrate-project{id}</c>), а не документ: переноситься весь проєкт. Постановка
    /// <c>Coalesced</c> — НЕ витісняє нічого (перенос під блоком проєкту обривати посеред пачок немає сенсу, а
    /// чужі задачі іншого типу ціль не зачіпає). Пошук уже поставленого переносу додатково перевіряє
    /// <c>Running</c>: черга в базі ставила б другий перенос ПОЗАДУ виконуваного.
    /// </para>
    /// </remarks>
    public Task<string> EnqueueAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode, CancellationToken ct)
        => EnqueueAsync(documentId, targetVersionId, mode, renames: null, ct);

    /// <summary>Ставить перенос у чергу з мапою перейменувань (форма мапи перевіряється одразу, зміст — у задачі).</summary>
    /// <param name="documentId">Документ, з якого відкрили перенос.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі.</returns>
    public Task<string> EnqueueAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, CancellationToken ct)
        => EnqueueAsync(documentId, targetVersionId, mode, renames, acceptGuardedOverwrite: false, ct);

    /// <summary>Ставить перенос у чергу з мапою перейменувань і згодою на перезапис похідних значень (ACC-OW).</summary>
    /// <param name="documentId">Документ, з якого відкрили перенос.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода: див. <see cref="HandleAsync(long, int, VersionMigrationMode, bool, IReadOnlyList{VersionMigrationTableRename}?, bool, CancellationToken)"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі.</returns>
    public Task<string> EnqueueAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite, CancellationToken ct)
        => EnqueueAsync(documentId, targetVersionId, mode, renames, acceptGuardedOverwrite, lookupRemaps: null, ct);

    /// <summary>Ставить перенос у чергу з мапою перейменувань, згодою ACC-OW і мапою записів Lookup шапки.</summary>
    /// <param name="documentId">Документ, з якого відкрили перенос.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода на перезапис похідних значень.</param>
    /// <param name="lookupRemaps">Мапи Lookup; <c>null</c> — без мап (форма перевіряється одразу, зміст — у задачі).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі.</returns>
    public Task<string> EnqueueAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, CancellationToken ct)
        => EnqueueAsync(
            documentId, targetVersionId, mode, renames, acceptGuardedOverwrite, lookupRemaps,
            allowLockedDocuments: false, ct);

    /// <summary>Ставить перенос у чергу з усіма мапами запиту й згодою на шапку закритих документів.</summary>
    /// <param name="documentId">Документ, з якого відкрили перенос.</param>
    /// <param name="targetVersionId">Цільова версія того самого шаблону.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода на перезапис похідних значень.</param>
    /// <param name="lookupRemaps">Мапи Lookup; <c>null</c> — без мап.</param>
    /// <param name="allowLockedDocuments">Згода мігрувати шапку документів із поданими/затвердженими аркушами.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі.</returns>
    public async Task<string> EnqueueAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, bool allowLockedDocuments, CancellationToken ct)
    {
        var request = await ResolveAsync(documentId, targetVersionId, tolerateSame: false, ct).ConfigureAwait(false);
        VersionMigrationRenames.Validate(renames);
        VersionMigrationLookupRemaps.Validate(lookupRemaps);
        EnsureRangeAllowed();

        if (request.Archived)
        {
            throw ArchivedProject();
        }

        // ⛔ Пошук активної задачі та постановка мусять іти ПІД одним замком проєкту. Без нього два запити
        // (дві вкладки, дві людини) обидва не бачать активної задачі й обидва ставлять: коалесценція
        // планувальника Quartz між двома одночасними викликами НЕ атомарна (виміряно тестом гонки: два
        // різні `jobId`), тож друга людина діставала б зайву задачу, яка потім падала "вже перенесено".
        // Замок процесний: Quartz-режим однопроцесний за побудовою, а черга в базі між процесами
        // коалесціює атомарно на рівні SQL - там цей замок лише зменшує зайві постановки.
        var gate = ProjectGates.GetOrAdd(request.ProjectId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnqueueLockedAsync(
                    request, documentId, targetVersionId, mode, renames, acceptGuardedOverwrite, lookupRemaps,
                    allowLockedDocuments, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Замки постановки переносу за проєктом (записів небагато: по одному на проєкт, де переносили).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> ProjectGates = new();

    private async Task<string> EnqueueLockedAsync(
        Resolved request, long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, bool allowLockedDocuments, CancellationToken ct)
    {
        var documentIds = (await store.ListDocumentIdsAsync(request.ProjectId, ct).ConfigureAwait(false)).ToHashSet();
        var active = await FindActiveJobAsync(documentIds, ct).ConfigureAwait(false);
        if (active is not null)
        {
            if (active.CreatedByUserId == request.Profile.UserId)
            {
                return active.JobId;
            }

            throw MigrationInProgress(request.ProjectId);
        }

        // ⛔ Автор — у завданні: задача виконується поза HTTP-запитом і без нього бачила б анонімного
        // користувача (F-01, той самий прийом, що й застосування великого імпорту).
        var actor = new JobActor(
            currentUser.UserId ?? request.Profile.UserId,
            currentUser.UserName,
            currentUser.Language,
            [.. currentUser.GroupSids],
            currentUser.CorrelationId);

        var jobId = await jobs
            .EnqueueCoalescedAsync<IMigrateDocumentVersionJob>(
                request.IsPrimary ? TargetOf(request.ProjectId) : TargetOf(request.ProjectId, request.TemplateId),
                new MigrateDocumentVersionTask(
                    documentId, targetVersionId, mode.ToString(), actor,
                    renames is { Count: > 0 } ? renames : null,
                    acceptGuardedOverwrite,
                    lookupRemaps is { Count: > 0 } ? lookupRemaps : null,
                    allowLockedDocuments,
                    BackupConfirmation,
                    Range.ToString(),
                    FromPeriodKey),
                ct,
                currentUser.UserId)
            .ConfigureAwait(false);

        // ⛔ Друга лінія захисту (інший процес, "сліпий" пошук активних): коалесценція за ключем проєкту
        // (`migrate-project{id}`) віддає `jobId` ПЕРШОЇ постановки. Повернений `jobId` віддається лише якщо
        // задачу поставила ця сама людина; чужий не витікає - 409.
        var owner = await jobs.GetCreatedByUserIdAsync(jobId, ct).ConfigureAwait(false);
        if (owner is { } ownerId && ownerId != request.Profile.UserId)
        {
            throw MigrationInProgress(request.ProjectId);
        }

        // After that check: who is refused the job of another person has not got it.
        await jobs.MarkAskedAsync(jobId, currentUser.UserId, ct).ConfigureAwait(false);
        return jobId;
    }

    private static BusinessRuleException MigrationInProgress(int projectId)
        => new(
            ErrorCodes.JobStateConflict,
            $"Перенос проєкту {projectId} уже виконується за вказівкою іншого користувача.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-JOB-0409.migrationInProgress",
                ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Ціль задачі переносу: проєкт (переноситься весь).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <returns>Ключ цілі для злиття постановок.</returns>
    public static string TargetOf(int projectId)
        => string.Create(CultureInfo.InvariantCulture, $"migrate-project{projectId}");

    /// <summary>
    /// ✎ B74 P3 (D-576): ціль задачі переносу ПРИЄДНАНОГО шаблону — пара (проєкт, шаблон): постановка переносу шаблону B
    /// не зливається з переносом основного шаблону того самого проєкту (злиття віддало б <c>jobId</c> чужого переносу).
    /// Одночасно їх однаково не виконати: маркер переносу — на проєкті (другий отримає 409).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Приєднаний шаблон.</param>
    /// <returns>Ключ цілі для злиття постановок.</returns>
    public static string TargetOf(int projectId, int templateId)
        => string.Create(CultureInfo.InvariantCulture, $"migrate-project{projectId}-template{templateId}");

    /// <summary>
    /// Виконує перенос у задачі черги — від імені автора (<c>JobActorScope</c>), з прогресом.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="onProgress">Приймач прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Звіт: що перенесено.</returns>
    /// <remarks>
    /// ⛔ Усе перевіряється ще раз у мить виконання (право, видимість, грант, ціль, план): між постановкою
    /// і стартом право могли відкликати, версію — перенести. Відмова даних — той самий виняток, що й
    /// синхронного шляху (<c>ECR-SCHM-0422</c>, <c>ECR-DOC-0409</c>): задача стає <c>Failed</c> з його кодом,
    /// а документи лишаються на старій версії (атомарність — одна транзакція).
    /// </remarks>
    public Task<VersionMigrationRunResult> RunQueuedAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        VersionMigrationProgressReporter onProgress, CancellationToken ct)
        => RunQueuedAsync(documentId, targetVersionId, mode, renames: null, onProgress, ct);

    /// <summary>Виконує перенос у задачі черги з мапою перейменувань (її поставив запит; тут перевіряється ще раз).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="onProgress">Приймач прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Звіт: що перенесено.</returns>
    public Task<VersionMigrationRunResult> RunQueuedAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames,
        VersionMigrationProgressReporter onProgress, CancellationToken ct)
        => RunQueuedAsync(documentId, targetVersionId, mode, renames, acceptGuardedOverwrite: false, onProgress, ct);

    /// <summary>Виконує перенос у задачі черги з мапою перейменувань і згодою на перезапис похідних значень (ACC-OW).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода (її поставив запит; ПЛАН у задачі перераховується з нею).</param>
    /// <param name="onProgress">Приймач прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Звіт: що перенесено.</returns>
    public Task<VersionMigrationRunResult> RunQueuedAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        VersionMigrationProgressReporter onProgress, CancellationToken ct)
        => RunQueuedAsync(
            documentId, targetVersionId, mode, renames, acceptGuardedOverwrite, lookupRemaps: null, onProgress, ct);

    /// <summary>Виконує перенос у задачі черги з усіма необов'язковими мапами запиту (ACC-OW і Lookup шапки).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода ACC-OW.</param>
    /// <param name="lookupRemaps">Мапи записів Lookup шапки (їх поставив запит; ПЛАН у задачі перераховується з ними).</param>
    /// <param name="onProgress">Приймач прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Звіт: що перенесено.</returns>
    public Task<VersionMigrationRunResult> RunQueuedAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps,
        VersionMigrationProgressReporter onProgress, CancellationToken ct)
        => RunQueuedAsync(
            documentId, targetVersionId, mode, renames, acceptGuardedOverwrite, lookupRemaps,
            allowLockedDocuments: false, onProgress, ct);

    /// <summary>Виконує перенос у задачі черги з усіма мапами запиту й згодою на шапку закритих документів.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="mode">Режим.</param>
    /// <param name="renames">Мапа перейменувань; <c>null</c> — без мапи.</param>
    /// <param name="acceptGuardedOverwrite">Згода ACC-OW.</param>
    /// <param name="lookupRemaps">Мапи записів Lookup шапки.</param>
    /// <param name="allowLockedDocuments">Згода мігрувати шапку документів із поданими/затвердженими аркушами.</param>
    /// <param name="onProgress">Приймач прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Звіт: що перенесено.</returns>
    public async Task<VersionMigrationRunResult> RunQueuedAsync(
        long documentId, int targetVersionId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, bool allowLockedDocuments,
        VersionMigrationProgressReporter onProgress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onProgress);
        VersionMigrationRenames.Validate(renames);
        VersionMigrationLookupRemaps.Validate(lookupRemaps);

        await onProgress(StartedPercent, "jobs.migrateStarted", null, ct).ConfigureAwait(false);

        // ⛔ Перевірка прав ТУТ обов'язкова і не дублює ту, що в постановці: між постановкою і стартом
        // задачі право/видимість/грант Manage автора могли відкликати, а задача не має писати від імені
        // людини, яка вже не має права (мутаційний доказ — тест "Право_відкликане_до_старту_задачі…").
        // ⚠ Збіг версій у задачі - не помилка: постановка двох однакових переносів (друга пішла позаду
        // виконуваної в черзі в базі) дає зелену задачу "вже перенесено", а не зайву червону.
        var request = await ResolveAsync(documentId, targetVersionId, tolerateSame: true, ct).ConfigureAwait(false);
        if (request.SourceVersionId == request.Target.Id)
        {
            return await AlreadyMigratedAsync(request, ct).ConfigureAwait(false);
        }

        var dto = await ApplyAsync(
                request, documentId, mode, renames, acceptGuardedOverwrite, lookupRemaps, allowLockedDocuments, onProgress, ct)
            .ConfigureAwait(false);

        return dto is null
            ? await AlreadyMigratedAsync(request, ct).ConfigureAwait(false)
            : new VersionMigrationRunResult(
                dto.ToVersion, dto.DocumentCount, dto.TransferredValues, AlreadyMigrated: false,
                MappingsRemapped: dto.MappingsRemapped, MappingsUnmapped: dto.MappingsUnmapped)
            {
                TypedNotRecognised = dto.TypedColumns,
                PausedMappingsLeft = dto.PausedMappingsLeft,
            };
    }

    private async Task<VersionMigrationRunResult> AlreadyMigratedAsync(Resolved request, CancellationToken ct)
    {
        var documents = await store.ListDocumentIdsAsync(request.ProjectId, ct).ConfigureAwait(false);

        return new VersionMigrationRunResult(request.Target.Version, documents.Count, 0, AlreadyMigrated: true);
    }

    private const int StartedPercent = 3;
    private const int PlanningPercent = 8;
    private const int StoreFloorPercent = 15;
    private const int StoreCeilingPercent = 97;

    /// <summary>Що з'ясовують швидкі перевірки до плану: профіль, проєкт, ціль; ✎ B74 P3 — шаблон пари.</summary>
    private sealed record Resolved(
        AccessProfile Profile, int ProjectId, int SourceVersionId, TemplateVersion Target, bool Archived,
        int TemplateId = 0, bool IsPrimary = true);

    /// <summary>
    /// ✎ B74 P3 (D-576): пара (проєкт, шаблон) документа — її версія вихідна, і сховище відтепер бачить лише документи
    /// цього шаблону. Нова версія шаблону переносить разом усі документи ЦЬОГО шаблону в проєкті; інші шаблони — незалежні.
    /// </summary>
    private async Task<VersionMigrationTemplatePair> UsePairAsync(long documentId, CancellationToken ct)
    {
        var pair = await store.ReadTemplatePairAsync(documentId, ct).ConfigureAwait(false)
                   ?? throw DocumentVisibility.NotFound(documentId);
        store.UseTemplate(pair.TemplateId, pair.IsPrimary);
        return pair;
    }

    private async Task<Resolved> ResolveAsync(long documentId, int targetVersionId, bool tolerateSame, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);

        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw DocumentVisibility.NotFound(documentId);
        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw DocumentVisibility.NotFound(documentId);
        RequireProjectManage(profile, projectId);

        // ⛔ Ціль — версія ТОГО САМОГО шаблону, що й документ (версія пари); версія іншого шаблону проєкту — та сама
        // відмова migrateOtherTemplate, що й чужого шаблону.
        var pair = await UsePairAsync(documentId, ct).ConfigureAwait(false);
        var target = await RequireTargetAsync(pair.CurrentVersionId, targetVersionId, tolerateSame, ct).ConfigureAwait(false);
        var archived = project.Status == ProjectStatus.Archived || project.IsArchiving;

        // ⛔ D-474 (4): річний проєкт не переїжджає на версію з розкладкою «копія на місяць» — у нього один період на рік.
        if (project.PeriodKind == PeriodKind.Yearly && target.Layout == TemplateLayout.PerMonthCopies)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                "Річний проєкт потребує версії шаблону з розкладкою «рік, місяці в колонках».",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.yearlyProjectNeedsYearLayout",
                    ["versionId"] = targetVersionId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // F250: a version that brings the first month columns makes a pair that can't be made any more. A project that has them already takes the next
        // version of its template as before: it is not the move that puts them together.
        if (await Projects.MonthColumnGuard.FindMisfitAsync(templates, project.PeriodKind, [target.Id], ct).ConfigureAwait(false) is { } misfit
            && await templates.FindWithMonthColumnsAsync([pair.CurrentVersionId], ct).ConfigureAwait(false) is null)
        {
            throw Projects.MonthColumnGuard.Refusal(misfit, Projects.MonthColumnGuard.MoveMessageKey);
        }

        return new Resolved(profile, projectId, pair.CurrentVersionId, target, archived, pair.TemplateId, pair.IsPrimary);
    }

    /// <summary>Незавершена задача переносу будь-якого документа цього проєкту; <c>null</c> — немає.</summary>
    private async Task<JobSummary?> FindActiveJobAsync(HashSet<long> projectDocumentIds, CancellationToken ct)
    {
        var freshAfter = clock.UtcNow - ActiveJobStaleAfter;

        // Код у переліку — повне ім'я типу (черга в базі) або коротке (Quartz): порівняння за хвостом.
        foreach (var state in new[] { "Running", "Queued" })
        {
            var recent = await jobs
                .ListRecentAsync(new JobListFilter(State: state, JobCodeSuffix: nameof(IMigrateDocumentVersionJob)), ActiveJobScanLimit, ct)
                .ConfigureAwait(false);

            var found = recent.FirstOrDefault(j =>
                j.DocumentId is { } doc
                && projectDocumentIds.Contains(doc)

                // A job that waits writes nothing while it waits; only a running one shows by its silence that it is dead.
                && (state == "Queued" || j.UpdatedAt >= freshAfter)
                && (j.JobCode.EndsWith(nameof(IMigrateDocumentVersionJob), StringComparison.Ordinal)));

            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static ConcurrencyConflictException ArchivedProject()
        => new(
            ErrorCodes.DocumentSubmitted,
            "Проєкт архівовано: документи архівного проєкту не переносяться.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.migrateProjectArchived",
                ["lockedSheets"] = "0",
                ["refusals"] = ArchivedRefusals,
            });

    private static readonly string[] ArchivedRefusals = ["projectArchived"];

    /// <summary>Ключ каталогу повідомлення стадії; ключі — літералами (сторож каталогу шукає саме їх).</summary>
    private static string StageKey(string stage) => stage switch
    {
        VersionMigrationStages.Instances => "jobs.migrateInstances",
        VersionMigrationStages.NewRows => "jobs.migrateNewRows",
        VersionMigrationStages.Header => "jobs.migrateHeader",
        VersionMigrationStages.Index => "jobs.migrateIndex",
        VersionMigrationStages.Workflow => "jobs.migrateWorkflow",
        VersionMigrationStages.Validation => "jobs.migrateValidation",
        VersionMigrationStages.Finish => "jobs.migrateFinish",
        _ => "jobs.migrateCells",
    };

    /// <returns>Звіт; <c>null</c> — лише для фонової задачі: проєкт під блоком уже на цільовій версії.</returns>
    private async Task<DocumentVersionMigrationDto?> ApplyAsync(
        Resolved request, long documentId, VersionMigrationMode mode,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, bool allowLockedDocuments,
        VersionMigrationProgressReporter? onProgress, CancellationToken ct)
    {
        var profile = request.Profile;
        var projectId = request.ProjectId;
        var target = request.Target;
        var archived = request.Archived;

        DocumentVersionMigrationDto? result = null;
        var grantedUsers = new GrantedUsers([], Overflow: false);
        var formulaTables = 0;
        IReadOnlyList<CalculationTarget> rowChanges = [];
        RecalcIntentRef? migrationIntent = null;

        // ⛔ Б1 (P1-1/P1-2): ДВІ транзакції з зафіксованим маркером «міграція в процесі» між ними.
        //  T1 — блок проєкту, структура документів, план, відмови; наприкінці ставить маркер і КОМІТИТЬСЯ: відтоді писарі
        //      (`SheetEditGate`) і читачі (фільтр API) відмовляють 409 ECR-DOC-4091, тож напівстан діапазонів ніхто не бачить.
        //  Важка частина — діапазонами з комітом, без відкритої транзакції (ні блокувань, ні закріпленого журналу).
        //  T2 — повторний блок проєкту, шапка/склад/екземпляри/гранти, аудит і мапінги збору, ПЕРЕМИКАННЯ ВЕРСІЇ І ЗНЯТТЯ
        //      МАРКЕРА однією командою. Обрив між ними лишає маркер; повторний запуск бачить його, планує заново (уже
        //      перенесене рахується перенесеним) і доводить до кінця.
        PlannedMigration planned = null!;
        var current = 0;
        var sameVersion = false;
        VersionMigrationStepReporter? onStep = null;

        // F183: the journal is read before the locks, else nobody could save meanwhile. The price: a number typed in the seconds between is not named.
        // Before the first month: it compares what has been saved since its own reading, and that one should stay short.
        var typedNumbers = await PrepareTypedNumbersAsync(projectId, request.SourceVersionId, target, renames, ct).ConfigureAwait(false);

        // The long reading of the first month, before anybody has to wait for the move.
        var prepared = await PrepareAnchorFillAsync(
            documentId, projectId, request.SourceVersionId, target, mode, archived, renames, acceptGuardedOverwrite, lookupRemaps,
            allowLockedDocuments, ct).ConfigureAwait(false);
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ План перераховується ПІД блоком рядка проєкту: між сухим
            // прогоном і підтвердженням у колонку, яку нова версія прибирає,
            // могли ввести значення. Перевірка на знімку з минулого запиту
            // пропустила б саме ту втрату, від якої вона захищає.
            current = await store.LockProjectVersionAsync(projectId, innerCt).ConfigureAwait(false)
                          ?? throw DocumentVisibility.NotFound(documentId);
            if (current == target.Id)
            {
                // Фонова задача: інший перенос на ту саму ціль встиг раніше - це не помилка (див. RunQueuedAsync).
                if (onProgress is not null)
                {
                    sameVersion = true;
                    return;
                }

                throw SameVersion(target.Id);
            }

            // F325: the project may have been archived while the move waited for this lock.
            archived = archived || await periods.IsProjectArchivedOrArchivingAsync(projectId, innerCt).ConfigureAwait(false);

            // Маркер іншого переносу (на іншу ціль) не перекриваємо; на ту саму ціль — це відновлення після обриву.
            // ✎ B74 P3 (D-576): маркер — на ПРОЄКТІ (не на парі): перенос одного шаблону зупиняє писарів усіх шаблонів проєкту.
            if (await store.ReadMigrationMarkerAsync(projectId, innerCt).ConfigureAwait(false) is { } marked && marked != target.Id)
            {
                throw MigrationInProgress(projectId);
            }

            // ⛔ L6-02: структура КОЖНОГО документа проєкту — винятково, за
            // зростанням `DocumentId`, ДО плану. Писарі (правка, імпорт, рядок,
            // подання, шапка, перерахунок) беруть її спільно першою дією, тож
            // далі жоден із них не комітиться між планом і `ApplyAsync`: план
            // бачить усе зафіксоване, а запис, що чекав, після коміту побачить
            // нову версію і відмовить (`DocumentStructure.EnsureUnchanged`).
            // Доти блокувався лише рядок `doc.Project`, якого писарі не беруть:
            // значення, введене в колонку, яку нова версія прибирає, між
            // плануванням і `DELETE` губилося при відповіді 200.
            foreach (var id in await store.ListDocumentIdsAsync(projectId, innerCt).ConfigureAwait(false))
            {
                await structureGate.EnterStructureAsync(id, exclusive: true, innerCt).ConfigureAwait(false);
            }

            if (onProgress is not null)
            {
                await onProgress(PlanningPercent, "jobs.migratePlanning", null, innerCt).ConfigureAwait(false);
            }

            planned = await PlanAsync(
                documentId, projectId, current, target, mode, archived, dryRun: false, renames,
                acceptGuardedOverwrite, lookupRemaps, allowLockedDocuments, innerCt, prepared, typedNumbers, profile).ConfigureAwait(false);
            var (dto, plan, foreignKeys) = (planned.Dto, planned.Plan, planned.ForeignKeys);
            var sheetNames = dto.CanApply && planned.HeaderMonths is not { Count: > 0 }
                ? new Dictionary<string, LocalizedText>()
                : (await metadata.GetAsync(current, innerCt).ConfigureAwait(false)).Sheets
                    .DistinctBy(s => s.Code).ToDictionary(s => s.Code, s => s.NameL10n, StringComparer.Ordinal);

            // Only a refusal names the periods.
            var kind = dto.CanApply && planned.HeaderMonths is not { Count: > 0 }
                ? null
                : await periods.FindPeriodKindAsync(documentId, innerCt).ConfigureAwait(false);

            // The one refusal of every way that writes the header. An archived project says more about itself.
            if (planned.HeaderMonths is { Count: > 0 } headerMonths && !dto.Refusals.Contains("projectArchived"))
            {
                var named = await SeenItemsAsync(
                    request.Profile,
                    [.. headerMonths.Select(m => new LockedSheetItem(m.DocumentId, m.SheetCode, m.PeriodKey, nameof(DocumentStatus.Approved), Affected: true))],
                    innerCt).ConfigureAwait(false);
                var anyMonthHidden = named.Count < headerMonths.Count;
                throw HeaderApprovalRule.Refusal(
                    [.. named.Select(m => (m.SheetCode, m.PeriodKey))], sheetNames,
                    anyMonthHidden ? HeaderApprovalRule.AndHiddenMessageKey : HeaderApprovalRule.MessageKey, anyMonthHidden, kind);
            }

            var unbound = dto.Refusals.Contains("bindingsNotMapped")
                ? await store.ListUnmappedBindingsAsync(
                        current, plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId), MonthColumnMap(plan), innerCt)
                    .ConfigureAwait(false)
                : [];
            var (told, anyHidden) = await SeenByAsync(request.Profile, dto, planned.DifferenceColumns, innerCt).ConfigureAwait(false);
            ThrowIfRefused(
                told, foreignKeys, plan.RenameConflicts, acceptGuardedOverwrite, plan.LookupGuardedValues,
                planned.AssignmentConflicts, plan.MonthLinkConflicts, sheetNames, unbound, anyHidden, kind);

            // ⛔ Без підтвердженого бекапу великий перенос не стартує: частина комірок фіксується діапазонами, відкат -
            // лише відновленням з копії. Перевіряється ДО маркера - відмова нічого не залишає.
            if (plan.TransferredValues >= BackupConfirmationThreshold && string.IsNullOrWhiteSpace(BackupConfirmation))
            {
                throw new BusinessRuleException(
                    ErrorCodes.GuardedChangeWithoutStrategy,
                    $"Переноситься {plan.TransferredValues} значень (від {BackupConfirmationThreshold}): потрібне підтвердження резервної копії бази " +
                    "(поле backupConfirmation — шлях і/або час бекапу).",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-SCHM-0422.migrateBackupRequired",
                        ["transferredValues"] = plan.TransferredValues.ToString(CultureInfo.InvariantCulture),
                        ["threshold"] = BackupConfirmationThreshold.ToString(CultureInfo.InvariantCulture),
                    });
            }

            grantedUsers = await store.ListUsersWithGrantsAsync(plan, MaxInvalidatedUsers, innerCt).ConfigureAwait(false);

            if (onProgress is not null)
            {
                var denominator = Math.Max(1L, plan.TransferredValues);
                var reached = StoreFloorPercent;
                onStep = async (stage, stepsDone, steps, changedRows, stepCt) =>
                {
                    // Крок вважається виконаним на частку змінених рядків відносно кількості значень, що
                    // переїздять (оцінка: різні кроки міняють різну кількість рядків), але не більше 90 %:
                    // доки пачки йдуть, крок не «закінчений». Відсоток не повертається назад.
                    var fraction = changedRows <= 0 ? 0d : Math.Min(0.9d, (double)changedRows / denominator);
                    var span = StoreCeilingPercent - StoreFloorPercent;
                    var percent = StoreFloorPercent + (int)(span * ((stepsDone + fraction) / Math.Max(1, steps)));
                    reached = Math.Max(reached, Math.Min(percent, StoreCeilingPercent));

                    await onProgress(
                        reached,
                        StageKey(stage),
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["rows"] = changedRows.ToString(CultureInfo.InvariantCulture),
                        },
                        stepCt).ConfigureAwait(false);
                };
            }

            // Маркер «міграція в процесі» — ОСТАННЄ в T1: комітиться разом з нею й відразу блокує писарів і читачів.
            await store.BeginMigrationAsync(projectId, target.Id, plan, profile.UserId, innerCt).ConfigureAwait(false);

            // ⛔ Початок переносу - у журнал безпеки ТІЄЮ САМОЮ транзакцією, що фіксує маркер (завершення пише T2). Обірваний
            // перенос лишає слід «розпочато» без «перенесено».
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow, StartedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        documentId,
                        projectId,
                        fromVersionId = current,
                        toVersionId = target.Id,
                        mode = dto.Mode.ToString(),
                        transferredValues = dto.TransferredValues,
                        backupConfirmation = BackupConfirmation is { Length: > 500 } longValue ? longValue[..500] : BackupConfirmation,
                    }),
                    profile.UserId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        if (sameVersion)
        {
            return null;
        }

        // ── Важка частина: діапазони з комітом, без транзакції ──
        await store.MoveDataAsync(projectId, target.Id, planned.Plan, onStep, ct).ConfigureAwait(false);

        var carriedPi = CellBindingCarryPlan.None;

        // ── T2: решта переносу й перемикання версії; маркер знімається тією самою командою ──
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // After a lost deadlock this runs again: what the first attempt carried was rolled back.
            carriedPi = CellBindingCarryPlan.None;
            var lockedVersion = await store.LockProjectVersionAsync(projectId, innerCt).ConfigureAwait(false)
                                ?? throw DocumentVisibility.NotFound(documentId);
            if (lockedVersion != current)
            {
                // Хтось довів перенос до кінця чи змінив версію між транзакціями: нічого не пишемо.
                throw SameVersion(target.Id);
            }

            foreach (var id in await store.ListDocumentIdsAsync(projectId, innerCt).ConfigureAwait(false))
            {
                await structureGate.EnterStructureAsync(id, exclusive: true, innerCt).ConfigureAwait(false);
            }

            var otherBindings = await RequireSameBindingsAsync(current, target.Id, planned, innerCt).ConfigureAwait(false);

            var (dto, plan, extended) = (planned.Dto, planned.Plan, planned.Extended);

            // ⛔ Усе нижче (аудит, мапінги збору) може відмовити й відкочується разом з T2 — до перемикання версії.
            async Task BeforeCellsAsync(CancellationToken _)
            {
                formulaTables = plan.FormulaChanges.Count;

                // fx-binding-change-marks-months: other bindings give other numbers, so the months are marked and calculated again too.
                if (otherBindings)
                {
                    formulaTables = Math.Max(formulaTables, 1);
                }

                // ✎ LAND-YEAR L3: перехід на рік — перерахунок ЗАВЖДИ: місячні колонки результатів і формул отримують
                // значення від власників-місяців (закриті місяці перерахунок не пише, їхнє лишається перенесеним на місці).
                if (planned.YearTransition)
                {
                    formulaTables = Math.Max(formulaTables, 1);
                }

                // Point 61: what reads these numbers has to be worked out again without them. Before the marks are taken off
                // below: a cell whose mark goes counts as calculated again, and a number a person typed must not be taken for one of a formula.
                if (await TakeNumbersWithoutFormulaAsync(projectId, current, target.Id, plan, ofResults: false, profile.UserId, innerCt).ConfigureAwait(false))
                {
                    formulaTables = Math.Max(formulaTables, 1);
                }

                // ✎ D-461: позначки вже переїхали за колонками (діапазони); ті, яких цільова формула не дозволяє, —
                // знімаються, комірка знову обчислена (перерахунок проєкту нижче), журнал — FormulaRestored.
                var released = await ReleaseLostOverridesAsync(projectId, target.Id, profile.UserId, plan.FromPeriodKey, innerCt).ConfigureAwait(false);
                if (released > 0)
                {
                    formulaTables = Math.Max(formulaTables, 1);
                }

                // After the marks: a number typed over the formula has just become one of them, and no methodology writes over it either.
                if (await TakeNumbersWithoutFormulaAsync(projectId, current, target.Id, plan, ofResults: true, profile.UserId, innerCt).ConfigureAwait(false))
                {
                    formulaTables = Math.Max(formulaTables, 1);
                }

                // ⛔ Слід переносу значень Lookup шапки — на КОЖЕН документ, у ТІЙ САМІЙ транзакції (відкат переносу
                // відкочує й аудит). Старі id взято ДО запису, під блоком проєкту. ⚠ Перерахунок тут НЕ ставиться: кількості
                // комірок і результати не змінюються, а формули з HDR.<Lookup> ремап не охоплює (див. контракт).
                if (plan.LookupRemaps.Count > 0)
                {
                    var events = BuildLookupRemapEvents(planned.LookupRows, plan, projectId, current, target.Id, profile.UserId);
                    if (events.Count > 0)
                    {
                        await audit.WriteSecurityEventsAsync(events, innerCt).ConfigureAwait(false);
                    }
                }

                // Before the mappings are written: whoever connects a cell takes this lock first too.
                var carriesPi = piCells is not null
                    && await piCells.HoldAsync(
                        await metadata.GetAsync(current, innerCt).ConfigureAwait(false), await metadata.GetAsync(target.Id, innerCt).ConfigureAwait(false),
                        plan, innerCt).ConfigureAwait(false);

                // ⛔ D-1: мапінги збору — в ТІЙ САМІЙ транзакції, що й документи й версія проєкту: збій відкочує все,
                // і збір не опиняється між версіями. Рахується те, що справді перенесено (мапінг могли додати між
                // планом і оновленням — він теж переїде, якщо його колонка є в мапі).
                var remapped = await store
                    .RemapCollectionMappingsAsync(
                        plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId),
                        extended.CollectionMappingIds ?? [], innerCt)
                    .ConfigureAwait(false);

                // ⛔ D-1b: мапінги подій джерела (документи проєкту) і прив'язки вікна — там само, тією ж транзакцією;
                // рішення плану (відповідники, зайняті цілі) перераховано під блоком проєкту вище.
                await store
                    .RemapEventAndWindowMapsAsync(
                        projectId, extended, plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId),
                        innerCt)
                    .ConfigureAwait(false);
                if (carriesPi)
                {
                    (carriedPi, dto) = await CarryPiCellsAsync(projectId, current, target.Id, planned, dto, profile, innerCt).ConfigureAwait(false);
                }

                result = dto with
                {
                    Applied = true,
                    MappingsRemapped = remapped + extended.Events.Count + extended.Windows.Count,
                };

                // ⛔ F2-03 (аудит R11): журнал — В ТІЙ САМІЙ транзакції (`AuditWriter` бере поточну
                // транзакцію контексту): перенос структури всіх документів проєкту не комітиться без
                // сліду. Доти запис ішов після коміту й міг загубитися.
                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                        JsonSerializer.Serialize(new
                        {
                            documentId,
                            projectId,
                            fromVersionId = result.FromVersionId,
                            toVersionId = result.ToVersionId,
                            mode = result.Mode.ToString(),
                            documents = result.DocumentCount,
                            transferredValues = result.TransferredValues,
                            mappingsRemapped = result.MappingsRemapped,
                            renames = plan.Items.Count(i => i.Kind == "Renamed"),

                            // F342: each binding has a line of its own; here how many, and the cells without a source now. Codes of the template only.
                            piSourcesCarried = carriedPi.Carry.Count == 0 ? (int?)null : carriedPi.Carry.Count,
                            piSourcesLost = carriedPi.Lost.Count == 0 ? (int?)null : carriedPi.Lost.Sum(l => l.Cells),
                            piSourcesLostCells = carriedPi.Lost.Count == 0 ? null : carriedPi.Lost.Take(MaxPiCellsKept).Select(l => l.Path).ToList(),

                            // ✎ P-1123-4: заявлені перепідписання одиниць (без перерахунку): шлях колонки, було → стало, скільки
                            // значень лишилось як є. ⛔ Без значень — лише адреса в шаблоні й коди одиниць.
                            unitRelabels = plan.Items.Where(i => i.Kind == VersionMigrationResolvedRelabel.Kind)
                                .Select(i => new { path = i.Path, from = i.OldValue, to = i.NewValue, values = i.Values })
                                .ToList(),

                            // LP-32: подані/затверджені пари «аркуш × період», перенесені без змін; «зачеплених» при
                            // застосуванні немає (вони були б відмовою), поле лишається для єдиної форми запису.
                            lockedSheetsCarried = result.LockedSheetsCarried,
                            lockedSheetsAffected = result.LockedSheetsAffected,
                            // LP-41: скільки таблиць додали/змінили формули; > 0 — після коміту ставиться перерахунок.
                            formulaTables = plan.FormulaChanges.Count,

                            // ACC-OW: скільки введених значень перезапише формула за згодою (0 без прапора) і в скількох
                            // комірках шаблону. ⛔ Лише кількості: ні адрес, ні значень.
                            guardedOverwritten = acceptGuardedOverwrite ? plan.GuardedOverwritableValues : 0L,
                            guardedOverwrittenCells = acceptGuardedOverwrite ? plan.GuardedOverwrites.Count : 0,

                            // Мапи Lookup шапки: скільки значень переписано й по скількох полях. ⛔ Лише кількості.
                            lookupRemapped = plan.LookupRemappedValues,
                            lookupRemapTargets = plan.LookupRemaps.Select(r => r.HeaderFieldDefId).Distinct().Count(),
                            backupConfirmation = BackupConfirmation is { Length: > 500 } longValue ? longValue[..500] : BackupConfirmation,

                            // ✎ LAND-YEAR L3 (план §d.3): мапа «стара немісячна колонка × місяць → місячна колонка» — щоб
                            // історія місячної колонки знайшла рядки aud.CellChange, записані ДО переносу на старий Id.
                            // ⛔ Лише ідентифікатори колонок шаблону; null — перенос без зміни розкладки.
                            monthColumns = plan.MonthColumns.Count == 0
                                ? null
                                : plan.MonthColumns
                                    .OrderBy(c => c.SourceColumnDefId).ThenBy(c => c.MonthNumber)
                                    .Select(c => new { o = c.SourceColumnDefId, m = c.MonthNumber, n = c.TargetColumnDefId })
                                    .ToList(),

                            // F183: the columns the person was told about; codes of the template only.
                            typedNotRecognised = dto.TypedColumns,
                            monthTransferredValues = planned.YearTransition ? plan.MonthTransferredValues : (long?)null,
                            recomputedValues = planned.YearTransition ? plan.RecomputedValues : (long?)null,

                            // ✎ LAND-YEAR L3 (B-static): скільки немісячних значень якір року дістав з найпізнішого місяця.
                            nonMonthCopiedToAnchor = planned.YearTransition ? plan.NonMonthCopiedToAnchor : (long?)null,
                            nonMonthAnchorRowsCreated = planned.YearTransition ? plan.NonMonthAnchorRowsCreated : (long?)null,
                            nonMonthAnchorInstancesCreated = planned.YearTransition ? plan.NonMonthAnchorInstancesCreated : (long?)null,
                        }),
                        profile.UserId, currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);

                // F191: the same move in the history of its documents, for those who may not open the audit trail.
                await audit.WriteStructureChangeAsync(
                    VersionMoveRecord.For(
                        clock.UtcNow, projectId, request.TemplateId, request.IsPrimary, dto, plan.FromPeriodKey, profile.UserId, currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);
            }

            // Read before the completion removes the marker: it covers the ranges of an interrupted attempt too.
            var migrationStart = await store.ReadMigrationStartAsync(projectId, innerCt).ConfigureAwait(false);
            if (plan.NewRows.Count > 0 && calculation is not null)
            {
                plan = plan with { AddedRowMonths = await AddedRowMonthsAsync(projectId, plan, calculation, innerCt).ConfigureAwait(false) };
            }

            var pathStart = versionPath is null ? null : await versionPath.ReadStartAsync(projectId, current, innerCt).ConfigureAwait(false);
            await store.CompleteAsync(projectId, target.Id, plan, onStep, BeforeCellsAsync, innerCt).ConfigureAwait(false);

            // F187: in the transaction of the move, and before the typed numbers are looked for: their entries are told apart by it.
            if (versionPath is not null && pathStart is not null)
            {
                await audit.WriteStructureChangeAsync(
                    VersionPathRecord.For(
                        clock.UtcNow, projectId, pathStart, current, target.Id, target.Version, plan,
                        await versionPath.CountRenamesAsync(projectId, pathStart.TemplateId, innerCt).ConfigureAwait(false),
                        profile.UserId, currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);
            }

            await KeepTypedNumbersAsync(projectId, current, target.Id, plan, planned.YearTransition, profile.UserId, innerCt).ConfigureAwait(false);

            // An empty removed row is not journalled, but a formula may count it: its month is queued together with the journalled ones.
            rowChanges = migrationStart is { } start
                ? [.. (await store.ListRowChangesAsync(projectId, start.StartedAt, innerCt).ConfigureAwait(false)).Union(start.RemovedRowMonths)]
                : [];

            // The jobs are queued after the commit and may fail for good: until then the months below must not look up to date. The
            // project job (a formula changed) recalculates every month, otherwise only the months with changed rows are queued.
            if (unlocked is not null && (formulaTables > 0 || rowChanges.Count > 0))
            {
                await unlocked.MarkMigratedAsync(projectId, formulaTables > 0 ? null : rowChanges, innerCt).ConfigureAwait(false);
            }

            // integ-recalc-self-heal (A1): the recalculation intent commits with the migration; a lost after-commit enqueue is
            // retried by the outbox dispatcher instead of waiting for a manual «Recalculate». The same for the months with changed rows:
            // the submit gate holds their documents by the intent until the jobs exist.
            migrationIntent = result is null
                ? null
                : await Calculations.RecalcOutboxSteps
                    .TryAddAsync(
                        recalcOutbox,
                        formulaTables > 0 ? Calculations.RecalcIntents.ForMigration(projectId, formulaTables, clock.UtcNow)
                            : calculation is not null ? Calculations.RecalcIntents.ForDocumentPeriods(projectId, rowChanges) : null,
                        innerCt)
                    .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⛔ Профіль у кеші не бачить зміни грантів, яка не рухає відбиток груп
        // (прямі ролі): без явного скидання закрита колонка лишалася б доступною
        // до TTL (60 хв). Скидаються ВСІ записи користувача (будь-який відбиток
        // груп); збій або переповнення переліку — скидання всього кешу, не 500.
        GrantProfileInvalidation.Run(profileCache, log, grantedUsers);

        // RPT-STABLE Part B: шкала версій змінилась - скидаємо кеш (інші вузли побачать за TTL; писарі читають свіжо).
        timeline?.Invalidate(projectId);

        if (result is not null && piCells is not null)
        {
            await piCells.ForgetAsync(await metadata.GetAsync(target.Id, CancellationToken.None).ConfigureAwait(false), carriedPi, CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (result is not null)
        {
            // A binding saved between the check of T2 and its commit: named in the log, the move stays.
            await VersionMigrationBindingDifferences
                .LogLateChangesAsync(
                    log, projectId,
                    async () => planned.LockedSheets.Count == 0
                        ? []
                        : LaterDifferences(await DifferencesAsync(current, target.Id, planned.Plan, CancellationToken.None).ConfigureAwait(false), planned))
                .ConfigureAwait(false);
        }

        // ⛔ Перенос уже закомічено: хвіст після коміту НЕ бере токена запиту (обрив з'єднання чи зупинка процесу не мають
        // пропустити перерахунок чи вʼюхи вже перенесеного проєкту; F13 RC #872 P2-2). Порядок — спершу перерахунок
        // (дані), потім вʼюхи SSRS (другорядний шар).

        // ⛔ LP-41: нова/змінена формула без перерахунку лишається порожньою до явної дії людини (інкрементний
        // шлях не бере формул поза зміненими комірками). Один coalesced перерахунок проєкту — лише коли план
        // щось додав чи змінив і лише ПІСЛЯ коміту; сухий прогін і перенос без змін формул нічого не ставлять.
        if (migrationIntent is { } intent)
        {
            await recalcOutbox!.DispatchNowAsync(intent, CancellationToken.None).ConfigureAwait(false);
        }
        else if (result is not null && formulaTables > 0)
        {
            await MigrationRecalculation
                .EnqueueAsync(jobs, log, clock.UtcNow, projectId, formulaTables, CancellationToken.None)
                .ConfigureAwait(false);
        }
        else if (result is not null && rowChanges.Count > 0 && calculation is not null)
        {
            // fx-migration-rowchange-audit: rows changed without a formula change - the numbers of these documents may differ,
            // so they are queued. The project job above covers the rows too: never both.
            await MigrationRecalculation
                .EnqueueRowChangesAsync(jobs, calculation, log, projectId, rowChanges, CancellationToken.None)
                .ConfigureAwait(false);
        }

        // ⛔ V-5: нові аліаси колонок (cfg.ColumnRename) діють у стабільних вʼюхах лише після генерації; без неї
        // звіти SSRS на старому коді колонки для перенесеного проєкту порожні до перезапуску чи наступної публікації.
        // Генерація — фоновою задачею ReportViewsTask (P-4b), не в запиті: на Land вона триває хвилини (F13 P2-1).
        if (result is not null)
        {
            await MigrationReportViews
                .EnqueueAsync(
                    jobs, reportViewStatus, log, target.TemplateId, target.Id, planned.Plan.ColumnRenames.Count,
                    profile.UserId, currentUser.CorrelationId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return result!;
    }

    /// <summary>
    /// The document months a recalculation may write now. An empty row the template adds changes no approved or closed number: it
    /// was right for the version it was approved in, so there the row is not an input change (coordinator decision, #1449).
    /// </summary>
    private async Task<IReadOnlyList<CalculationTarget>> AddedRowMonthsAsync(
        int projectId, VersionMigrationPlan plan, ICalculationTrigger trigger, CancellationToken ct)
    {
        var documents = await store.ListDocumentIdsAsync(projectId, ct).ConfigureAwait(false);
        var months = await store.ListPeriodKeysAsync(projectId, ct).ConfigureAwait(false);
        return await trigger.FilterRecalculableAsync(
            [.. from d in documents from m in months where m >= plan.FromPeriodKey select new CalculationTarget(d, new Domain.ValueObjects.PeriodKey(m))],
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ D-461: після переносу колонок знімає позначки, яких формула ЦІЛЬОВОЇ версії не дозволяє, і пише журнал
    /// (<c>FormulaRestored</c>, причина «Version migration», старе значення). Повертає кількість знятих.
    /// </summary>
    private async Task<int> ReleaseLostOverridesAsync(int projectId, int targetVersionId, int userId, int fromPeriodKey, CancellationToken ct)
    {
        if (formulaOverrides is null)
        {
            return 0;
        }

        var to = await metadata.GetAsync(targetVersionId, ct).ConfigureAwait(false);
        // ✎ RPT-STABLE B2: перенос «з місяця» не чіпає періодів до X - їхні ручні значення лишаються на старій версії.
        // ⛔ B74 P3 (D-576): лише позначки документів пари — колонки інших шаблонів проєкту не належать цільовій версії, і
        // без фільтра їхні ручні значення «втратились» би (знято позначку) переносом чужого шаблону.
        var documents = (await store.ListDocumentIdsAsync(projectId, ct).ConfigureAwait(false)).ToHashSet();
        var marks = OfDocuments(
            InScope(await formulaOverrides.ReadProjectAsync(projectId, ct).ConfigureAwait(false), fromPeriodKey), documents);
        Func<int, int?> targetColumnOf = column => to.ColumnsById.ContainsKey(column) ? column : null;
        var fillers = await store.ReadFillersAsync([.. marks.Select(m => m.Address.ColumnDefId).Distinct()], ct).ConfigureAwait(false);
        var lost = FormulaOverrideMigration.Lost(marks, targetColumnOf, to, fillers);

        // ✎ Аудит 31.10 (F2): цільова комірка без жодної формули — позначка знімається, але значення лишається
        // ЗВИЧАЙНИМ введеним (`IsCalculated = 0`, без `ReleaseAsync`): доти воно ставало «обчисленим» у колонці вводу, а
        // журнал казав `FormulaRestored` з `NewValue = null`, хоча формули немає й значення не змінилося. Журнал —
        // `FormulaOverride` (людське походження, як і було: сторожі інтеграції й далі бачать значення людини) зі
        // значенням без змін і окремою причиною `UnformulatedReason`.
        var unformulated = FormulaOverrideMigration.Unformulated(marks, targetColumnOf, to);
        if (lost.Count == 0 && unformulated.Count == 0)
        {
            return 0;
        }

        if (lost.Count > 0)
        {
            await formulaOverrides.ReleaseAsync([.. lost.Select(m => m.Address)], ct).ConfigureAwait(false);
        }

        if (unformulated.Count > 0)
        {
            await formulaOverrides.ApplyAsync([], [.. unformulated.Select(m => m.Address)], ct).ConfigureAwait(false);
        }

        var now = clock.UtcNow;
        await audit.WriteCellChangesAsync(
            [
                .. lost.Select(m => new CellChangeRecord(
                    now, m.Address, m.DocumentId, m.RowKey, OldValue: m.Value, NewValue: null, userId,
                    CellChangeOrigins.FormulaRestored, IsLateEdit: false, CorrelationId: null,
                    Reason: FormulaOverrideMigration.Reason)),
                .. unformulated.Select(m => new CellChangeRecord(
                    now, m.Address, m.DocumentId, m.RowKey, OldValue: m.Value, NewValue: m.Value, userId,
                    CellChangeOrigins.FormulaOverride, IsLateEdit: false, CorrelationId: null,
                    Reason: FormulaOverrideMigration.UnformulatedReason)),
            ],
            ct).ConfigureAwait(false);

        return lost.Count;
    }

    /// <summary>How many numbers of removed formulas are taken away and journalled at one go.</summary>
    private const int NumbersWithoutFormulaPortion = 10_000;

    /// <summary>
    /// Point 61: takes the numbers of formulas that the new version does not have out of the computed columns, with an entry in the journal for each that was
    /// not empty. In portions, so the memory does not grow with the project. Without such a column nothing is asked of the database.
    /// </summary>
    /// <remarks>
    /// <c>ofResults</c>: the columns that a methodology fills now, whose cell nobody writes any more; <c>false</c> - those that nothing fills. A rollup writes
    /// over the number, so it stays until then.
    /// </remarks>
    /// <returns>Whether there was one.</returns>
    private async Task<bool> TakeNumbersWithoutFormulaAsync(
        int projectId, int sourceVersionId, int targetVersionId, VersionMigrationPlan plan, bool ofResults, int userId, CancellationToken ct)
    {
        var to = await metadata.GetAsync(targetVersionId, ct).ConfigureAwait(false);
        var columns = ColumnsWithoutFormula.Of(await metadata.GetAsync(sourceVersionId, ct).ConfigureAwait(false), to, plan);
        var fillers = columns.Count == 0
            ? ColumnFillers.None
            : await store.ReadFillersAsync([.. columns.Select(c => c.TargetColumnDefId)], ct).ConfigureAwait(false);
        columns = await ColumnsWithoutFormula.OfProjectAsync(
            [.. columns.Where(c => !fillers.Totals.Contains(c.TargetColumnDefId) && fillers.Results.Contains(c.TargetColumnDefId) == ofResults)],
            async () => (await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false))?.PeriodKind).ConfigureAwait(false);
        if (columns.Count == 0)
        {
            return false;
        }

        var closed = await periods.FindClosedMonthsAsync(
            await store.ListDocumentIdsAsync(projectId, ct).ConfigureAwait(false),
            [.. (await store.ListPeriodKeysAsync(projectId, ct).ConfigureAwait(false)).Where(p => p >= plan.FromPeriodKey)], ct).ConfigureAwait(false);

        var any = false;
        IReadOnlyList<NumberWithoutFormula> taken;
        do
        {
            taken = await store
                .TakeNumbersWithoutFormulaAsync(projectId, plan.FromPeriodKey, columns, closed, NumbersWithoutFormulaPortion, ct)
                .ConfigureAwait(false);
            List<NumberWithoutFormula> numbers = [.. taken.Where(n => n.ValueNumeric is not null || n.ValueString is not null)];
            if (numbers.Count > 0)
            {
                any = true;
                var now = clock.UtcNow;
                await audit.WriteCellChangesAsync(
                    [
                        .. numbers.Select(n => new CellChangeRecord(
                            now, new CellAddress(new Domain.ValueObjects.PeriodKey(n.PeriodKey), n.TableRowId, n.ColumnDefId), n.DocumentId, n.RowKey,
                            OldValue: n.ValueNumeric?.ToString(CultureInfo.InvariantCulture) ?? n.ValueString, NewValue: null, userId,
                            CellChangeOrigins.Recalculation, IsLateEdit: false, CorrelationId: null, Reason: ColumnsWithoutFormula.Reason)),
                    ],
                    ct).ConfigureAwait(false);
            }
        }
        while (taken.Count == NumbersWithoutFormulaPortion);

        return any;
    }

    /// <summary>
    /// Події аудиту «значення Lookup шапки перенесено на запис нового довідника» — по одній на документ.
    /// </summary>
    /// <remarks>
    /// ⛔ Лише id (старий/новий запис) і код поля; тексту дозволу в журналі немає. <c>locked</c> — інформативно:
    /// у документа є подані/затверджені аркуші; на допуск переносу не впливає (шапка не дані аркуша).
    /// </remarks>
    private List<SecurityEventRecord> BuildLookupRemapEvents(
        IReadOnlyList<HeaderLookupValueRow> rows, VersionMigrationPlan plan, int projectId,
        int fromVersionId, int toVersionId, int userId)
    {
        var map = plan.LookupRemaps.ToDictionary(r => (r.HeaderFieldDefId, r.OldEntryId));
        var codes = plan.LookupRemaps.GroupBy(r => r.HeaderFieldDefId).ToDictionary(g => g.Key, g => g.First().FieldCode);
        var now = clock.UtcNow;
        var events = new List<SecurityEventRecord>();

        foreach (var document in rows.Where(r => r.EntryId is { } e && map.ContainsKey((r.HeaderFieldDefId, e)))
                     .GroupBy(r => r.DocumentId).OrderBy(g => g.Key))
        {
            var fields = document
                .OrderBy(r => codes[r.HeaderFieldDefId], StringComparer.Ordinal)
                .Select(r => new
                {
                    code = codes[r.HeaderFieldDefId],
                    oldEntryId = r.EntryId!.Value,
                    newEntryId = map[(r.HeaderFieldDefId, r.EntryId!.Value)].NewEntryId,
                    locked = r.Locked,
                })
                .ToList();

            events.Add(new SecurityEventRecord(
                now, LookupRemapEventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    documentId = document.Key,
                    projectId,
                    fromVersionId,
                    toVersionId,
                    fields,
                }),
                userId, currentUser.CorrelationId));
        }

        return events;
    }

    /// <summary>Перелік версій, на які можна перенести документ.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<DocumentVersionMigrationTargetsDto> ListTargetsAsync(long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);

        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw DocumentVisibility.NotFound(documentId);
        _ = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
            ?? throw DocumentVisibility.NotFound(documentId);
        RequireProjectManage(profile, projectId);

        // ✎ B74 P3 (D-576): чинна версія — версія пари документа; цілі — версії ЙОГО шаблону.
        var pair = await UsePairAsync(documentId, ct).ConfigureAwait(false);
        var current = await versions.GetAsync(pair.CurrentVersionId, ct).ConfigureAwait(false);
        var all = await templates
            .ListVersionsForTemplatesAsync([current.TemplateId], int.MaxValue, ct)
            .ConfigureAwait(false);

        var targets = all.GetValueOrDefault(current.TemplateId, [])
            .Where(v => v.Id != current.Id && v.Status == TemplateVersionStatus.Published)
            .OrderByDescending(v => v.Id)
            .ToList();

        return new DocumentVersionMigrationTargetsDto(projectId, current.Id, current.Version, targets, _fromMonthEnabled);
    }

    /// <summary>Розв'язаний обсяг переносу: межа для сховища (0 — увесь проєкт), ефективний початок, попередження.</summary>
    private sealed record RangeInfo(
        int FromPeriodKey, int? Effective, IReadOnlyList<VersionMigrationWarning>? Warnings, IReadOnlyList<int> PeriodKeys);

    private static BusinessRuleException RangeError(string key, string message, params (string Name, int Value)[] details)
    {
        var map = new Dictionary<string, object?> { ["messageKey"] = key };
        foreach (var (name, value) in details)
        {
            map[name] = value.ToString(CultureInfo.InvariantCulture);
        }

        return new BusinessRuleException(ErrorCodes.GuardedChangeWithoutStrategy, message, map);
    }

    /// <summary>
    /// RPT-STABLE Part B: обсяг переносу. <c>WholeProject</c> можливий лише при одному сегменті шкали; <c>FromMonth</c> -
    /// з періоду X проєкту, не раніше початку останнього сегмента; для проєкту з таблицею «місяці в колонках» (Q-17) X
    /// не січня зсувається на січень цього року (рішення людини 30.10) - попередження.
    /// </summary>
    private async Task<RangeInfo> ResolveRangeAsync(
        int projectId, TemplateVersion source, TemplateVersion target, TemplateVersionSnapshot from, TemplateVersionSnapshot to,
        CancellationToken ct)
    {
        if (target.Status != TemplateVersionStatus.Published)
        {
            throw RangeError("err.ECR-SCHM-0422.migrateTargetNotPublished", $"Target version {target.Id} is not published.");
        }

        var periodKeys = await store.ListPeriodKeysAsync(projectId, ct).ConfigureAwait(false);
        timeline?.Invalidate(projectId);   // план читає шкалу свіжо: вона може змінитись іншим вузлом
        var entries = timeline is null
            ? []
            // ✎ B2 L0 (A-1): шкала ПАРИ (проєкт, шаблон цілі) — рядки інших шаблонів проєкту сюди не потрапляють.
            : await timeline.GetAsync(projectId, target.TemplateId, ct).ConfigureAwait(false);
        int? first = periodKeys.Count == 0 ? null : periodKeys[0];

        if (Range == VersionMigrationRange.WholeProject)
        {
            if (entries.Count > 1)
            {
                throw RangeError(
                    "err.ECR-SCHM-0422.migrateWholeProjectMultiVersion",
                    $"Проєкт {projectId} має кілька версій шаблону за періодами: перенос усього проєкту недоступний.");
            }

            return new RangeInfo(0, first, null, periodKeys);
        }

        if (FromPeriodKey is not { } requested)
        {
            throw RangeError("err.ECR-SCHM-0422.migrateFromMonthRequired", "A 'from month' migration needs fromPeriodKey.");
        }

        if (periodKeys.Count == 0 || !periodKeys.Contains(requested))
        {
            throw RangeError("err.ECR-SCHM-0422.migrateFromMonthInvalid", $"Period {requested} does not belong to project {projectId}.", ("periodKey", requested));
        }

        // A version of the year layout keeps one copy of EVERY table for the year, also with no "months in columns" table: split
        // between two versions, the values in the anchor month and the approvals of the later months would not see each other.
        var hasMonths = source.Layout == TemplateLayout.YearWithMonthColumns
                        || target.Layout == TemplateLayout.YearWithMonthColumns
                        || from.Sheets.Concat(to.Sheets).SelectMany(s => s.Tables)
                            .Any(t => !t.IsDeleted && t.LayoutKind == TableLayoutKind.MonthsInColumns);
        var (effective, shifted) = Ecr.Domain.ValueObjects.ProjectVersionTimeline.EffectiveFrom(requested, hasMonths);

        // Січень року X міг бути до початку проєкту: беремо перший наявний період не раніше за нього.
        effective = periodKeys.First(p => p >= effective);

        var segmentFrom = entries.Count == 0 ? 0 : entries[^1].FromPeriodKey;
        if (effective < segmentFrom)
        {
            throw RangeError(
                "err.ECR-SCHM-0422.migrateFromMonthBeforeSegment",
                $"Період {requested} раніше початку чинного сегмента версій ({segmentFrom}).",
                ("periodKey", requested), ("segmentFrom", segmentFrom));
        }

        List<VersionMigrationWarning>? warnings = null;
        if (shifted)
        {
            warnings =
            [
                new VersionMigrationWarning("effectiveFromShiftedToJanuary", "documents.migrateWarnEffectiveFromJanuary", effective),
            ];
        }

        // ✎ B2 L2 (рішення людини 3б): поле шапки, яке було у версії-джерелі й зникло в новій, переніс видаляє для ВСІХ
        // періодів (шапка не періодна), у тому числі для тих, що лишаються на старій версії. Відома межа — людина мусить
        // побачити це ДО застосування. Попередження — у тому самому переліку, без зміни контракту (код — вільний рядок).
        // Лише коли є періоди до X: при X = перший період стара версія ніде не лишається.
        if (effective > periodKeys[0] && HasDroppedHeaderFields(from, to))
        {
            warnings ??= [];
            warnings.Add(new VersionMigrationWarning("headerFieldsLostForAllPeriods", "documents.migrateWarnHeaderFieldsLost", effective));
        }

        // Початок = перший період проєкту дорівнює «увесь проєкт» для сховища (нема періодів до X).
        return new RangeInfo(effective <= periodKeys[0] ? 0 : effective, effective, warnings, periodKeys);
    }

    /// <summary>Чи є поле шапки (за кодом), яке є у версії-джерелі й відсутнє (або видалене) у цільовій.</summary>
    private static bool HasDroppedHeaderFields(TemplateVersionSnapshot from, TemplateVersionSnapshot to)
    {
        var kept = to.HeaderFields.Where(f => !f.IsDeleted).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        return from.HeaderFields.Any(f => !f.IsDeleted && !kept.Contains(f.Code));
    }

    /// <summary>
    /// RPT-STABLE Part B + R-2: пари «колонка → колонка» для <c>cfg.ColumnRename</c>: змінився код КОЛОНКИ або код ТАБЛИЦІ
    /// (таблицю перейменовано мапою) — тоді й колонки з тим самим кодом, щоб стабільна вʼюха й міжперіодні формули знайшли
    /// відповідник.
    /// </summary>
    /// <remarks>
    /// ✎ B130: пари впорядковані за (From, To) — ключем <c>PK_ColumnRename</c>: вставка 6b (<c>FinishSql</c>) іде в порядку
    /// ключа. Повтори прибирає сам SQL (<c>DISTINCT</c> у <c>ColumnRenameInsertSql</c>), не цей список.
    /// </remarks>
    internal static IReadOnlyList<(int FromColumnDefId, int ToColumnDefId)> RenamePairs(
        VersionMigrationPlan plan, TemplateVersionSnapshot from, TemplateVersionSnapshot to)
    {
        var fromTables = from.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id, t => t.Code);
        var toTables = to.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id, t => t.Code);
        return [.. plan.Columns
            .Where(c => from.ColumnsById.TryGetValue(c.SourceColumnDefId, out var f)
                        && to.ColumnsById.TryGetValue(c.TargetColumnDefId, out var t)
                        && (!string.Equals(f.Code, t.Code, StringComparison.Ordinal)
                            || (fromTables.TryGetValue(f.TableDefId, out var ft) && toTables.TryGetValue(t.TableDefId, out var tt)
                                && !string.Equals(ft, tt, StringComparison.Ordinal))))
            .Select(c => (c.SourceColumnDefId, c.TargetColumnDefId))
            .OrderBy(p => p.SourceColumnDefId)
            .ThenBy(p => p.TargetColumnDefId)];
    }

    /// <summary>
    /// ✎ D-461 + LAND-YEAR L3: позначки ручних значень, що не переживуть перенос. Позначка немісячної колонки з місячними
    /// цілями оцінюється на цілі МІСЯЦЯ СВОГО ПЕРІОДУ (сховище переносить її туди ж, <c>PeriodKey % 100</c>).
    /// </summary>
    private static List<ProjectFormulaOverride> LostOverrides(
        IReadOnlyList<ProjectFormulaOverride> marks, Dictionary<int, int> columnMap,
        IReadOnlyList<VersionMigrationMonthColumn> monthColumns, TemplateVersionSnapshot to, ColumnFillers fillers)
    {
        int? Resolve(int column) => columnMap.TryGetValue(column, out var mapped) ? mapped : to.ColumnsById.ContainsKey(column) ? column : null;

        if (monthColumns.Count == 0)
        {
            return FormulaOverrideMigration.Lost(marks, Resolve, to, fillers);
        }

        var months = monthColumns.ToDictionary(c => (c.SourceColumnDefId, c.MonthNumber), c => c.TargetColumnDefId);
        var sources = monthColumns.Select(c => c.SourceColumnDefId).ToHashSet();
        var lost = FormulaOverrideMigration.Lost([.. marks.Where(m => !sources.Contains(m.Address.ColumnDefId))], Resolve, to, fillers);
        foreach (var group in marks.Where(m => sources.Contains(m.Address.ColumnDefId)).GroupBy(m => m.Address.PeriodKey.Value % 100))
        {
            var month = group.Key;
            lost.AddRange(FormulaOverrideMigration.Lost(
                [.. group], column => months.TryGetValue((column, month), out var target) ? target : null, to, fillers));
        }

        return lost;
    }

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): конфлікти кроку якоря — у коди цільової версії (аркуш, таблиця, колонка). Невідомий
    /// ідентифікатор (не мав би траплятися: колонки якоря взято з цього ж знімка) — сам ідентифікатор текстом.
    /// </summary>
    private static List<NonMonthConflictItem> AnchorConflictItems(VersionMigrationAnchorFill fill, TemplateVersionSnapshot to)
    {
        var tables = to.Sheets.SelectMany(s => s.Tables.Select(t => (Sheet: s.Code, Table: t)))
            .ToDictionary(x => x.Table.Id, x => (x.Sheet, x.Table.Code));
        return [.. fill.Conflicts.Select(c =>
        {
            var (sheet, table) = tables.TryGetValue(c.TableDefId, out var found)
                ? found
                : (string.Empty, c.TableDefId.ToString(CultureInfo.InvariantCulture));
            var column = to.ColumnsById.TryGetValue(c.ColumnDefId, out var def)
                ? def.Code
                : c.ColumnDefId.ToString(CultureInfo.InvariantCulture);
            return new NonMonthConflictItem(c.DocumentId, sheet, table, c.RowKey, column, c.Values);
        })];
    }

    /// <summary>For each difference the columns of the old version its column comes from: the limits of a reader are set on them.</summary>
    private static List<IReadOnlyList<int>> SourceColumnsOf(VersionMigrationAnchorFill fill, VersionMigrationPlan plan)
    {
        if (fill.Conflicts.Count == 0)
        {
            return [];
        }

        var sources = plan.Columns.ToLookup(c => c.TargetColumnDefId, c => c.SourceColumnDefId);
        return [.. fill.Conflicts.Select(c => (IReadOnlyList<int>)[.. sources[c.ColumnDefId]])];
    }

    /// <summary>RPT-STABLE B2: позначки ручних значень лише в періодах, які перенос зачіпає (0 - усі).</summary>
    private static IReadOnlyList<ProjectFormulaOverride> InScope(IReadOnlyList<ProjectFormulaOverride> marks, int fromPeriodKey)
        => fromPeriodKey == 0 ? marks : [.. marks.Where(m => m.Address.PeriodKey.Value >= fromPeriodKey)];

    /// <summary>✎ B74 P3 (D-576): позначки лише документів пари (документи інших шаблонів проєкту перенос не чіпає).</summary>
    private static IReadOnlyList<ProjectFormulaOverride> OfDocuments(
        IReadOnlyList<ProjectFormulaOverride> marks, HashSet<long> documentIds)
        => marks.All(m => documentIds.Contains(m.DocumentId)) ? marks : [.. marks.Where(m => documentIds.Contains(m.DocumentId))];

    /// <summary>План переносу разом зі звітом, мапінгами й значеннями шапки, які читав аудит мап Lookup.</summary>
    private sealed record PlannedMigration(
        DocumentVersionMigrationDto Dto,
        VersionMigrationPlan Plan,
        IReadOnlyList<string> ForeignKeys,
        ExtendedMappingRemap Extended,
        IReadOnlyList<HeaderLookupValueRow> LookupRows,
        IReadOnlySet<int> LockedSheets,
        IReadOnlyList<VersionMigrationBindingDifference> BindingDifferences,
        int AssignmentConflicts = 0,
        bool YearTransition = false,
        VersionMigrationAnchorFill? AnchorFill = null,
        IReadOnlyList<ApprovedSheetMonth>? HeaderMonths = null)
    {
        /// <summary>For each of <see cref="DocumentVersionMigrationDto.NonMonthConflicts"/>, in its order: the columns the values are read from today.</summary>
        public IReadOnlyList<IReadOnlyList<int>> DifferenceColumns { get; init; } = [];

        /// <summary>F342: the PI bindings of cells that go along, and the cells that lose theirs.</summary>
        public CellBindingCarryPlan PiCells { get; init; } = CellBindingCarryPlan.None;
    }

    /// <summary>What the first month of a year needs, read before the documents are locked.</summary>
    /// <param name="State">The mark of the content before the reading (<see cref="IDocumentVersionMigrationStore.ReadContentStateAsync"/>).</param>
    /// <param name="SourceVersionId">The version the documents were on.</param>
    /// <param name="FromPeriodKey">The first month of the move.</param>
    /// <param name="Fill">The answer.</param>
    private sealed record PreparedAnchorFill(string State, int SourceVersionId, int FromPeriodKey, VersionMigrationAnchorFill Fill);

    /// <summary>
    /// Only for a move from "a copy per month" to "a year": its comparison of the months reads every cell of the documents, and under the
    /// lock nobody could save meanwhile. The rest of the plan is made again under the lock as before.
    /// </summary>
    private async Task<PreparedAnchorFill?> PrepareAnchorFillAsync(
        long documentId, int projectId, int sourceVersionId, TemplateVersion target, VersionMigrationMode mode, bool archived,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite, IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps,
        bool allowLockedDocuments, CancellationToken ct)
    {
        if (sourceVersionId == target.Id || target.Layout != TemplateLayout.YearWithMonthColumns
            || (await versions.GetAsync(sourceVersionId, ct).ConfigureAwait(false)).Layout != TemplateLayout.PerMonthCopies
            || await store.ReadContentStateAsync(projectId, ct).ConfigureAwait(false) is not { } state)
        {
            return null;
        }

        for (var last = false; ; last = true)
        {
            var planned = await PlanAsync(
                documentId, projectId, sourceVersionId, target, mode, archived, dryRun: true, renames, acceptGuardedOverwrite, lookupRemaps,
                allowLockedDocuments, ct, typedNumbers: new PreparedTypedNumbers(sourceVersionId, [])).ConfigureAwait(false);
            if (planned.AnchorFill is not { } fill)
            {
                return null;
            }

            // Somebody saved meanwhile: read once more here, where nobody waits. After that only the reading under the lock is left.
            var prepared = new PreparedAnchorFill(state, sourceVersionId, planned.Plan.FromPeriodKey, fill);
            if (last || await store.ReadContentStateAsync(projectId, ct).ConfigureAwait(false) is not { } after
                || string.Equals(after, state, StringComparison.Ordinal))
            {
                return prepared;
            }

            state = after;
        }
    }

    /// <summary>The columns with typed numbers at risk, read before the documents are locked.</summary>
    /// <param name="SourceVersionId">The version the documents were on.</param>
    /// <param name="Items">Items of the kind <see cref="TypedNotRecognisedKind"/>.</param>
    private sealed record PreparedTypedNumbers(int SourceVersionId, IReadOnlyList<VersionMigrationItem> Items);

    /// <summary>
    /// F183: only the definitions say which columns are in doubt, so the plan is made here without the cells. <c>null</c> - the months of the move are
    /// refused; the plan under the lock says so, after the checks that come before it.
    /// </summary>
    private async Task<PreparedTypedNumbers?> PrepareTypedNumbersAsync(
        int projectId, int sourceVersionId, TemplateVersion target, IReadOnlyList<VersionMigrationTableRename>? renames, CancellationToken ct)
    {
        if (sourceVersionId == target.Id)
        {
            return null;
        }

        var source = await versions.GetAsync(sourceVersionId, ct).ConfigureAwait(false);
        var from = await metadata.GetAsync(sourceVersionId, ct).ConfigureAwait(false);
        var to = await metadata.GetAsync(target.Id, ct).ConfigureAwait(false);
        RangeInfo range;
        try
        {
            range = await ResolveRangeAsync(projectId, source, target, from, to, ct).ConfigureAwait(false);
        }
        catch (BusinessRuleException)
        {
            return null;
        }

        var plan = VersionMigrationPlanner.Plan(
            from, to, [], new Dictionary<int, long>(), renames,
            monthColumns: await IsYearTransitionAsync(projectId, source, target, ct).ConfigureAwait(false));
        plan = plan with { FromPeriodKey = range.FromPeriodKey, ColumnRenames = RenamePairs(plan, from, to) };
        return new PreparedTypedNumbers(
            sourceVersionId, await TypedNotRecognisedAsync(projectId, from, to, sourceVersionId, target, plan, ct).ConfigureAwait(false));
    }

    private async Task<bool> IsYearTransitionAsync(int projectId, TemplateVersion source, TemplateVersion target, CancellationToken ct)
        => source.Layout == TemplateLayout.PerMonthCopies
           && target.Layout == TemplateLayout.YearWithMonthColumns
           && (await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false))?.PeriodKind == PeriodKind.Monthly;

    /// <summary>Підготовлені мапи Lookup: вхід планувальника, прочитані значення, цілі поза парою версій.</summary>
    private sealed record LookupPrepared(
        VersionMigrationLookupInput? Input,
        IReadOnlyList<HeaderLookupValueRow> Rows,
        IReadOnlyList<LookupRemapReportItem> NotApplied);

    private async Task<PlannedMigration> PlanAsync(
        long documentId, int projectId, int sourceVersionId, TemplateVersion target,
        VersionMigrationMode mode, bool archived, bool dryRun,
        IReadOnlyList<VersionMigrationTableRename>? renames, bool acceptGuardedOverwrite,
        IReadOnlyList<VersionMigrationLookupRemap>? lookupRemaps, bool allowLockedDocuments, CancellationToken ct,
        PreparedAnchorFill? prepared = null, PreparedTypedNumbers? typedNumbers = null, AccessProfile? reader = null)
    {
        var source = await versions.GetAsync(sourceVersionId, ct).ConfigureAwait(false);
        var from = await metadata.GetAsync(sourceVersionId, ct).ConfigureAwait(false);
        var to = await metadata.GetAsync(target.Id, ct).ConfigureAwait(false);
        EnsureRangeAllowed();   // також для фонової задачі: прапор могли вимкнути між постановкою і стартом
        IReadOnlyList<VersionMigrationBinding>? bindingsOfBoth = null;
        var range = await ResolveRangeAsync(projectId, source, target, from, to, ct).ConfigureAwait(false);
        var scope = await store.ReadScopeAsync(projectId, range.FromPeriodKey, ct).ConfigureAwait(false);

        // Без мап нових читань немає: шлях і кількість запитів як до мап Lookup.
        var lookup = await PrepareLookupAsync(projectId, from, to, lookupRemaps, ct).ConfigureAwait(false);

        // ✎ LAND-YEAR L3: місячний проєкт переходить з «копії на місяць» на «рік, місяці в колонках» — немісячні колонки
        // без відповідника за кодом шукають місячні цілі (C → C_M01..C_M12 або псевдоніми), селектори — «перерахується».
        var yearTransition = await IsYearTransitionAsync(projectId, source, target, ct).ConfigureAwait(false);

        var relabels = await VersionMigrationUnitRelabels.ResolveAsync(renames, from, units, ct).ConfigureAwait(false);
        var plan = VersionMigrationPlanner.Plan(
            from, to, scope.Cells, scope.HeaderValues, renames, lookup.Input, monthColumns: yearTransition, unitRelabels: relabels);
        plan = plan with { FromPeriodKey = range.FromPeriodKey, ColumnRenames = RenamePairs(plan, from, to) };

        // ✎ LAND-YEAR L3 (B-static): річний перегляд читає немісячний ввід із ЯКОРЯ року, а «копія на місяць» могла тримати
        // його лише в пізніших місяцях (Land doc 96, T8_00 — у 202609..202611, якір 202601 порожній). Колонки якоря — введені
        // немісячні колонки цільової версії; сам крок (копія з найпізнішого місяця, конфлікт — відмова) рахує сховище.
        if (yearTransition)
        {
            plan = plan with
            {
                AnchorColumns = [.. to.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted)
                    .SelectMany(t => t.Columns)
                    .Where(c => !c.IsDeleted && !c.IsMonthColumn && !c.IsComputed)
                    .Select(c => c.Id)
                    .Order()],
                SharedColumns = [.. to.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted)
                    .SelectMany(t => t.Columns)
                    .Where(c => !c.IsDeleted && !c.IsMonthColumn)
                    .OrderBy(c => c.Id)],
            };
        }

        // ✎ D-461: ручні значення, яких цільова формула не дозволяє, — пункти «OverrideLost» (перенос не блокують).
        var overrideMap = plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var marks = formulaOverrides is null
            ? []
            : OfDocuments(
                InScope(await formulaOverrides.ReadProjectAsync(projectId, ct).ConfigureAwait(false), range.FromPeriodKey),
                scope.DocumentIds.ToHashSet());

        // Asked once for the marks and for the numbers without a formula below; without either nothing is asked.
        var withoutFormula = await ColumnsWithoutFormula.OfProjectAsync(
            ColumnsWithoutFormula.Of(from, to, plan), () => periods.FindPeriodKindAsync(documentId, ct)).ConfigureAwait(false);
        var fillers = marks.Count == 0 && withoutFormula.Count == 0
            ? ColumnFillers.None
            : await store.ReadFillersAsync(
                [
                    .. withoutFormula.Select(c => c.TargetColumnDefId)
                        .Concat(marks.Select(m => overrideMap.GetValueOrDefault(m.Address.ColumnDefId, m.Address.ColumnDefId)))
                        .Concat(marks.Count == 0 ? [] : plan.MonthColumns.Select(c => c.TargetColumnDefId)).Distinct(),
                ],
                ct).ConfigureAwait(false);
        var lostOverrides = LostOverrides(marks, overrideMap, plan.MonthColumns, to, fillers);
        if (lostOverrides.Count > 0)
        {
            plan = plan with { Items = [.. plan.Items, .. FormulaOverrideMigration.Items(lostOverrides, from)] };
        }

        // Point 61: the numbers that go with their formulas are named before the person confirms. Nothing is asked without such a column.
        // A rollup writes another number into its column, as after any change of a formula. A methodology writes none, so there the number goes as well.
        withoutFormula = [.. withoutFormula.Where(c => !fillers.Totals.Contains(c.TargetColumnDefId))];
        IReadOnlyCollection<CalculationTarget>? closed = null;
        if (withoutFormula.Count > 0)
        {
            closed = await periods.FindClosedMonthsAsync(scope.DocumentIds, range.PeriodKeys, ct).ConfigureAwait(false);
            var numbers = await store.CountNumbersWithoutFormulaAsync(
                projectId, range.FromPeriodKey, withoutFormula, [.. closed.Where(c => c.PeriodKey.Value >= range.FromPeriodKey)], ct).ConfigureAwait(false);

            var periodKind = numbers.Count == 0 ? null : await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false);

            // A methodology goes on giving the number, so a month opened again shows that one and nothing is left to take away.
            var results = withoutFormula.Where(c => fillers.Results.Contains(c.TargetColumnDefId)).Select(c => c.SourceColumnDefId).ToHashSet();
            plan = plan with
            {
                Items =
                [
                    .. plan.Items,
                    .. ColumnsWithoutFormula.Items(numbers.Where(n => !n.Held), from, periodKind: periodKind),
                    .. ColumnsWithoutFormula.Items(
                        numbers.Where(n => n.Held && !results.Contains(n.SourceColumnDefId)), from, ColumnsWithoutFormula.KeptItemKind, periodKind),
                ],
            };
        }

        if (yearTransition && marks.Count > lostOverrides.Count)
        {
            var lost = lostOverrides.ToHashSet();
            var kindOfPeriods = await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false);
            plan = plan with
            {
                Items =
                [
                    .. plan.Items,
                    .. FormulaOverrideMigration.NotOnYearSheet([.. marks.Where(m => !lost.Contains(m))], overrideMap, to, range.PeriodKeys, from, kindOfPeriods),
                ],
            };
        }

        // ACC-OW: прапор знімає guardedWithData лише для нової комірочної формули на комірці зі значенням.
        var refusals = plan.RefusalsFor(mode, acceptGuardedOverwrite).ToList();

        // ⛔ LP-32 (locked-safe): подані/затверджені аркуші самі по собі перенос не блокують. Відмова — лише коли план
        // ЗАЧІПАЄ такий аркуш (див. `VersionMigrationPlan.TouchedSheets`): подане стосується СТАРОЇ структури, і
        // видати його за затвердження нової не можна. Решта лишається як є: `WorkflowSql` перемапує стани й журнал на
        // нові `SheetDefId`, значення переїжджають за кодами, перерахунок Submitted/Approved не пише.
        // ⚠ Аркуш, якого немає серед живих вихідної версії (не потрапив у `plan.Sheets`), `WorkflowSql` ВИДАЛИВ би
        // разом зі станом, тому рахується зачепленим.
        // ✎ LAND-YEAR L3 (B-static, рішення координатора): немісячна комірка без значення в якорі дістає значення
        // НАЙПІЗНІШОГО місяця року (тією самою транзакцією перемикання версії; бракує екземпляра таблиці чи рядків у
        // якорі — вони створюються); місяці не згодні — відмова з переліком, система мовчки не вибирає; значення якоря не
        // чіпається ніколи. Рахується ДО LP-32: запис у поданий/затверджений аркуш якоря — це зачеплений аркуш.
        var anchorFill = VersionMigrationAnchorFill.None;
        VersionMigrationAnchorFill? readFill = null;
        if (yearTransition && (plan.SharedColumns.Count > 0 || scope.LockedSheets > 0))
        {
            anchorFill = prepared is not null && prepared.SourceVersionId == sourceVersionId && prepared.FromPeriodKey == plan.FromPeriodKey
                         && string.Equals(prepared.State, await store.ReadContentStateAsync(projectId, ct).ConfigureAwait(false), StringComparison.Ordinal)
                ? prepared.Fill
                : await store.ReadAnchorFillAsync(projectId, plan, MaxItems, ct).ConfigureAwait(false);
            readFill = anchorFill;
            if (plan.AnchorColumns.Count == 0)
            {
                // Only calculated shared columns: the step that fills the first month does not run, the comparison still counts.
                anchorFill = VersionMigrationAnchorFill.None with { LockedChanges = anchorFill.LockedChanges };
            }

            plan = plan with
            {
                NonMonthCopiedToAnchor = anchorFill.Copies,
                NonMonthAnchorRowsCreated = anchorFill.RowsCreated,
                NonMonthAnchorInstancesCreated = anchorFill.InstancesCreated,
            };
            if (anchorFill.ConflictCells > 0)
            {
                refusals.Add("nonMonthConflict");
            }
        }

        var (changes, lateReaders) = await FindLockedMonthChangesAsync(
                scope, plan, anchorFill, source, target, to, range.PeriodKeys, BindingsAsync, ct)
            .ConfigureAwait(false);
        plan = plan with { LateColumnReaders = lateReaders };
        var locked = ClassifyLocked(
            scope, plan, from, AnchorWrittenSheets(anchorFill, plan, to),
            changes?.Months ?? new HashSet<LockedMonth>());

        // fx-binding-change-marks-months: what was bound before and after, for the columns named above. The bindings of now are also the
        // measure for the check at the switch of the version.
        // Only the approvals that read the present bindings, see LockedMonthChanges.
        var lockedSheets = source.WorkflowMode == WorkflowMode.None
            ? new HashSet<int>()
            : (scope.LockedSheetRefs ?? [])
                .Where(l => !l.HoldsBindings && string.Equals(l.Status, nameof(DocumentStatus.Approved), StringComparison.Ordinal))
                .Select(l => l.SheetDefId).ToHashSet();
        IReadOnlyList<VersionMigrationBindingDifference> differentBindings = lockedSheets.Count == 0
            ? []
            : [.. (await DifferencesAsync(sourceVersionId, target.Id, plan, ct).ConfigureAwait(false)).Where(d => lockedSheets.Contains(d.SourceSheetDefId))];
        var changedPaths = (changes?.Columns ?? []).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        if (locked.Touched > 0)
        {
            refusals.Add("sheetsLocked");
        }

        // fx-migration-changes-approved-month: the version touches nothing on the sheet, but the month would show another value.
        if (locked.MonthsChanged > 0)
        {
            refusals.Add(LockedMonthsChangeRefusal);
        }

        // ✎ V-7 (рішення PO 11.11, варіант А): ручне значення (D-461), яке перенос зняв би (`lostOverrides`), на
        // поданому/затвердженому аркуші змінює його дані (позначка, IsCalculated, журнал FormulaRestored), а перерахунок
        // такий аркуш не пише. Тому — відмова, доки аркуш не повернуть у роботу, як решта LP-32. Окрема причина: план
        // структури цей аркуш може й не зачіпати.
        var lockedOverrides = LockedOverrideTouches(lostOverrides, from, scope.LockedSheetRefs);
        if (lockedOverrides.Marks > 0)
        {
            refusals.Add("lockedOverridesLost");
        }

        // ⛔ Шапка закритого документа (є подані/затверджені аркуші) мігрується лише з явною згодою
        // (`allowLockedDocuments`, рішення людини 21.10): подане стосується значень шапки в тому вигляді, в якому його
        // подали. Рахуються документи, значення шапки яких справді перепише мапа.
        int? lockedDocumentCount = null;
        if (lookup.Input is not null)
        {
            var remapKeys = plan.LookupRemaps.Select(r => (r.HeaderFieldDefId, r.OldEntryId)).ToHashSet();
            lockedDocumentCount = lookup.Rows
                .Where(r => r.Locked && r.EntryId is { } e && remapKeys.Contains((r.HeaderFieldDefId, e)))
                .Select(r => r.DocumentId)
                .Distinct()
                .Count();
            if (lockedDocumentCount > 0 && !allowLockedDocuments)
            {
                refusals.Add("lookupLockedDocuments");
            }
        }

        // Owner, 23.12: with an approved month the entry stays, also with the consent above, which is left for submitted ones. The
        // header belongs to every month, so months before the start of a move «from a month» count too.
        IReadOnlyList<ApprovedSheetMonth> headerMonths = [];
        if (lockedDocumentCount > 0)
        {
            var remapped = plan.LookupRemaps.Select(r => (r.HeaderFieldDefId, r.OldEntryId)).ToHashSet();
            headerMonths = await store.ListApprovedMonthsAsync(
                [.. lookup.Rows.Where(r => r.Locked && r.EntryId is { } e && remapped.Contains((r.HeaderFieldDefId, e)))
                    .Select(r => r.DocumentId).Distinct()], ct).ConfigureAwait(false);
        }

        if (headerMonths.Count > 0)
        {
            refusals.Add(HeaderEntryApprovedRefusal);

            // The person sees them in the list of affected sheets; a month that is there already is not listed twice.
            var known = locked.Items.Where(i => i.Affected).Select(i => (i.DocumentId, i.SheetCode, i.PeriodKey)).ToHashSet();
            var added = headerMonths.Where(m => !known.Contains((m.DocumentId, m.SheetCode, m.PeriodKey)))
                .Select(m => new LockedSheetItem(m.DocumentId, m.SheetCode, m.PeriodKey, nameof(DocumentStatus.Approved), Affected: true)).ToList();
            var replaced = added.Select(i => (i.DocumentId, i.SheetCode, i.PeriodKey)).ToHashSet();
            List<LockedSheetItem> all = [.. added, .. locked.Items.Where(i => !replaced.Contains((i.DocumentId, i.SheetCode, i.PeriodKey)))];
            locked = locked with
            {
                Affected = locked.Affected + added.Count,
                Carried = Math.Max(0, locked.Carried - added.Count),
                Items = [.. all.OrderByDescending(i => i.Affected).Take(MaxLockedItems)],
                Truncated = locked.Truncated || all.Count > MaxLockedItems,
            };
        }

        if (archived)
        {
            refusals.Add("projectArchived");
        }

        // ⛔ Грант (заборона АБО дозвіл) на ресурсі, якого в новій версії за кодом немає,
        // нікуди не копіюється. Дозвіл теж звужує доступ (Read під Write проєкту — береться
        // найдрібніший рівень). Якщо ресурс просто перейменували, новий код лишився б без
        // обмеження (fail-open) — тому перенос відмовляє, доки грант на старому
        // ресурсі свідомо не зніме адміністратор безпеки.
        // ✎ LAND-YEAR L3: грант немісячної колонки з місячними цілями копіюється на кожну з них (FinishSql, @grantMap).
        var mappedColumns = plan.Columns.Select(c => c.SourceColumnDefId)
            .Concat(plan.MonthColumns.Select(c => c.SourceColumnDefId))
            .ToHashSet();
        var denied = await store.CountDenyGrantsAsync(
            [.. from.Sheets.Where(s => !s.IsDeleted && !plan.Sheets.ContainsKey(s.Id)).Select(s => s.Id)],
            [.. from.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted && !plan.Tables.ContainsKey(t.Id)).Select(t => t.Id)],
            [.. from.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns)
                .Where(c => !c.IsDeleted && !mappedColumns.Contains(c.Id)).Select(c => c.Id)],
            ct).ConfigureAwait(false);
        if (denied > 0)
        {
            refusals.Add("grantsNotMapped");
        }

        // ⛔ D-6 (+C-2): аркуш, якого цільова версія не має, з копіями (RS1). WorkflowSql видаляє і копію, а її екземпляри
        // таблиць іще живі (FK_TableInstance_SheetCopy) — T2 падав би 547 ПІСЛЯ закомічених діапазонів і лишав маркер.
        // Копія завжди має власні екземпляри, тож рахується будь-яка копія, а не лише з даними. У режимі «з місяця»
        // (FromPeriodKey > 0) склад документа не видаляється — відмова не потрібна.
        var removedSheets = from.Sheets.Where(s => !s.IsDeleted && !plan.Sheets.ContainsKey(s.Id)).Select(s => s.Id).ToList();
        if (range.FromPeriodKey == 0
            && await store.CountSheetCopiesAsync(projectId, removedSheets, ct).ConfigureAwait(false) > 0)
        {
            refusals.Add("sheetCopiesNotMapped");
        }

        // ⛔ D-10-b: мапа перейменовує таблицю X → Y, а передача зрізу під Y у документі вже є. Перейменування передачі
        // X дало б той самий ключ зрізу — 2601 на UQ_EditAssignment ПІСЛЯ маркера, відкат усього переносу із загальною
        // помилкою. Відмова — тут, на етапі плану: спершу зняти одну з двох передач.
        var assignmentConflicts = await store.CountAssignmentRenameConflictsAsync(projectId, plan, ct).ConfigureAwait(false);
        if (assignmentConflicts > 0)
        {
            refusals.Add("assignmentsConflict");
        }

        // ⛔ D-13: активна прив'язка методології до колонки вихідної версії, якої нема в цільовій, після
        // переносу не рахувала б нічого — колонка лишалася б порожньою без помилки. Блокуємо, доки
        // конфігуратор не перенесе прив'язку (клон версії тепер копіює їх сам) або не вимкне її.
        // ✎ LAND-YEAR L3: одна стара прив'язка немісячної колонки ↔ 12 прив'язок її місячних колонок.
        var columnMap = plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var unmappedBindings = plan.MonthColumns.Count == 0
            ? await store.CountUnmappedBindingsAsync(sourceVersionId, columnMap, ct).ConfigureAwait(false)
            : await store.CountUnmappedBindingsAsync(
                    sourceVersionId, columnMap, MonthColumnMap(plan), ct)
                .ConfigureAwait(false);
        if (unmappedBindings > 0)
        {
            refusals.Add("bindingsNotMapped");
        }

        // ⛔ D-1 (RC20): мапінг збору адресує колонку числовим ColumnDefId КОНКРЕТНОЇ версії; після переносу
        // проєкту матеріалізація шукає екземпляри за цією колонкою, і мапінг, що лишився на колонці старої версії,
        // «успішно» збирав би точки й нічого не писав. Мапінги з відповідником (за кодами — той самий план, що й
        // для комірок) переносяться в тій самій транзакції; активний мапінг без відповідника — відмова, як і для
        // прив'язок методологій (призупинений мапінг нічого не пише й перенос не блокує).
        var mappings = await store.ListCollectionMappingsAsync(sourceVersionId, ct).ConfigureAwait(false);

        // ⛔ D-1b P2-1/P2-2: колонка з відповідником ще не означає придатного місця — режим рядків таблиці мусить
        // збігатися, а рядок-адресат (TargetRowKey) фіксованої таблиці — існувати в цільовій версії.
        var collectionPlan = MappingRemapPlanner.PlanCollection(from, to, plan, mappings);
        var mappingsRemapped = collectionPlan.RemapIds.Count;
        var unmappedKeys = collectionPlan.Unmapped.Where(u => u.Active).Select(u => u.Mapping.ColumnPath).ToList();
        var unmappedCount = unmappedKeys.Count;

        // ⛔ D-1b (RC20): той самий клас дефекту для мапінгів подій джерела (адресують ТАБЛИЦЮ й колонки версії
        // і належать документу) і прив'язок вікна (таблиця + складені ключі колонок). Відповідність — за тим
        // самим планом (plan.Tables/plan.Columns); мапінги лише документів ЦЬОГО проєкту й лише таблиць двох
        // версій цього шаблону. Активний мапінг без відповідника (або з зайнятою ціллю) — та сама відмова.
        var eventMaps = await store.ListEventMapsAsync(scope.DocumentIds, ct).ConfigureAwait(false);
        var windowMaps = await store
            .ListRowWindowMapsAsync(
                [.. from.Sheets.Concat(to.Sheets).SelectMany(s => s.Tables).Select(t => t.Id)], ct)
            .ConfigureAwait(false);
        var extendedPlan = MappingRemapPlanner.Plan(from, to, plan, eventMaps, windowMaps);
        mappingsRemapped += extendedPlan.Remapped;
        var extendedUnmapped = extendedPlan.Unmapped.Where(u => u.IsActive).ToList();
        unmappedCount += extendedUnmapped.Count;
        unmappedKeys.AddRange(extendedUnmapped.Select(u => u.Key));

        if (unmappedCount > 0)
        {
            refusals.Add("mappingsNotMapped");
        }

        // ⛔ D1: правила й обов'язкові входи методології адресують колонки числовим ColumnDefId КОНКРЕТНОЇ версії
        // шаблону. Якщо методологія, прив'язана до цільової версії, має опубліковану версію з ключами на колонки
        // іншої версії цього шаблону, то після переносу предикат не збігається ніколи (прогін мовчки порожній), а
        // вимога Block блокує збереження назавжди. Блокується лише перенос, не публікація шаблону.
        // ✎ C1: ключі, чия колонка має відповідник за шляхом у цілі, перекладаються при читанні
        // (MethodologyKeyLocalizer) і сюди не потрапляють; відмова лишилась для колонок, втрачених у цілі.
        var foreignKeys = await store.ListForeignMethodologyKeysAsync(target.Id, MaxMethodologyKeysListed, ct)
            .ConfigureAwait(false);
        if (foreignKeys.Count > 0)
        {
            refusals.Add("methodologyKeysNotMapped");
        }

        // D-1b P3: мапінги глобальні, тож інші проєкти на вихідній версії після переносу не збиратимуться — звіт
        // каже скільки (лише кількість; перенос не блокується: інакше перший перенос у багатопроєктному шаблоні
        // неможливий).
        var others = await store.CountOtherProjectsOnVersionAsync(projectId, sourceVersionId, ct).ConfigureAwait(false);

        // Спершу те, що зачіпає введені дані, потім решта структури, потім вигляд.
        var ordered = plan.Items
            .OrderByDescending(i => i.Values > 0)
            .ThenByDescending(i => i.ChangeClass)
            .ThenBy(i => i.Path, StringComparer.Ordinal)
            .ToList();

        // F183: before the rest the typed numbers the next load may replace. It refuses nothing: the person can type them again after the move.
        // Read here only for the preview, and when another move has ended since the reading before the locks.
        var typed = typedNumbers?.SourceVersionId == sourceVersionId
            ? typedNumbers.Items
            : await TypedNotRecognisedAsync(projectId, from, to, sourceVersionId, target, plan, ct).ConfigureAwait(false);
        ordered.InsertRange(0, typed);

        // F342: a cell that would be left without its PI source is named with it before the confirmation.
        var pi = piCells is null ? CellBindingCarryPlan.None : await piCells.PlanAsync(projectId, from, to, plan, ct).ConfigureAwait(false);
        ordered.InsertRange(0, pi.Items(SeesSources(reader)));

        var noticeKind = changes is not null && changes.Notices.Any()
            ? await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false)
            : null;

        // First of all what a submitted or approved month would show differently: it decides whether to return the month to work.
        ordered.InsertRange(0, (changes?.Columns ?? []).Select(c => new VersionMigrationItem(
            c.Path, LockedMonthValueKind, ChangeClass.Presentation, c.Months))
            .Concat(differentBindings.Select(d => d.Item).Where(i => changedPaths.Contains(i.Path)))
            .Concat(changes?.NoticesOf(noticeKind) ?? []));

        // F268: only for the person who is about to confirm; the move itself makes the marks.
        var (toMark, owed) = approvedMarks is not null && dryRun
            ? await approvedMarks.FindAsync(projectId, MovedNumbersAsync, ct).ConfigureAwait(false)
            : ApprovedMarks.None;

        // F82: above all of them, the dialog shows only the first items. The numbers are not counted: that would read every cell of the project.
        ordered = [.. ordered.OrderByDescending(i => i.Kind == VersionMigrationPlanner.UnitLimitsEnforcedKind)];
        var shown = await VersionMigrationItemNames.ResolveAsync([.. ordered.Take(MaxItems)], units, registries,
            id => reader is null || Registries.RegistryAccess.IsDeniedIn(reader, id, projectId), currentUser.Language, ct).ConfigureAwait(false);
        shown = await VersionMigrationDefaultTexts.ResolveAsync(shown, from, to, plan, units, registries, groups,
            id => reader is null || Registries.RegistryAccess.IsDeniedIn(reader, id, projectId), currentUser.Language, ct).ConfigureAwait(false);
        IReadOnlyList<VersionMigrationWarning>? warnings = typed.Count == 0
            ? range.Warnings
            : [.. range.Warnings ?? [], new VersionMigrationWarning(TypedNotRecognisedWarning, "documents.migrateWarnTypedNotRecognised")];
        warnings = pi.Lost.Count == 0 ? warnings : [.. warnings ?? [], PiSourcesLost];
        warnings = owed ? [.. warnings ?? [], new VersionMigrationWarning(CalculationOwedWarning, "documents.migrateWarnCalculationOwed")] : warnings;

        var dto = new DocumentVersionMigrationDto(
            documentId, projectId, scope.DocumentIds.Count,
            source.Id, source.Version, target.Id, target.Version,
            mode, dryRun, Applied: false, CanApply: refusals.Count == 0, refusals,
            plan.TransferredValues, plan.LostValues, plan.GuardedValues, scope.LockedSheets,
            shown, ordered.Count > MaxItems,
            denied > 0 ? denied : null,
            mappingsRemapped,
            unmappedCount,
            unmappedCount == 0
                ? null
                : [.. unmappedKeys
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .Take(MaxMappingKeysListed)],
            others.Projects,
            others.Documents,
            locked.Carried,
            locked.Affected,
            locked.Items.Count == 0 ? null : locked.Items,
            locked.Truncated,
            plan.GuardedOverwritableValues,
            acceptGuardedOverwrite,
            plan.GuardedOverwrites.Count == 0 ? null : [.. plan.GuardedOverwrites.Take(MaxGuardedOverwriteItems)],
            plan.GuardedOverwrites.Count > MaxGuardedOverwriteItems,
            LookupRemapReport: lookup.Input is null && lookup.NotApplied.Count == 0
                ? null
                : await VersionMigrationItemNames.LookupReportForAsync(
                    [.. plan.LookupReport.Concat(lookup.NotApplied).OrderBy(i => i.Target.Code, StringComparer.Ordinal)], from, to, groups,
                    id => reader is null || Registries.RegistryAccess.IsDeniedIn(reader, id, projectId), ct).ConfigureAwait(false),
            LookupRemapped: lookup.Input is null && lookup.NotApplied.Count == 0 ? null : plan.LookupRemappedValues,
            LockedDocumentCount: lockedDocumentCount,
            LostFormulaOverrides: lostOverrides.Count == 0 ? null : lostOverrides.Count,
            Range: Range,
            FromPeriodKey: Range == VersionMigrationRange.FromMonth ? FromPeriodKey : null,
            EffectiveFromPeriodKey: range.Effective,
            Warnings: warnings,
            LockedOverridesLost: lockedOverrides.Marks == 0 ? null : lockedOverrides.Marks,
            LockedOverrideItems: lockedOverrides.Items.Count == 0 ? null : lockedOverrides.Items,
            MonthTransferredValues: yearTransition ? plan.MonthTransferredValues : null,
            RecomputedValues: yearTransition ? plan.RecomputedValues : null,
            MonthColumnsUnmapped: plan.MonthColumnsUnmapped.Count == 0 ? null : [.. plan.MonthColumnsUnmapped.Take(MaxItems)],
            NonMonthCopiedToAnchor: yearTransition ? anchorFill.Copies : null,
            NonMonthConflicts: anchorFill.ConflictCells == 0 ? null : AnchorConflictItems(anchorFill, to),
            NonMonthConflictsTruncated: anchorFill.ConflictCells == 0 ? null : anchorFill.ConflictCells > anchorFill.Conflicts.Count,
            NonMonthAnchorRowsCreated: yearTransition ? anchorFill.RowsCreated : null,
            AnchorInstancesCreated: yearTransition ? anchorFill.InstancesCreated : null,
            NonMonthSkippedArchived: yearTransition ? anchorFill.SkippedArchived : null)
        {
            LockedOverrideSheets = lockedOverrides.Sheets == 0 ? null : lockedOverrides.Sheets,
            PausedMappingsLeft = collectionPlan.Unmapped.Count(u => !u.Active) + extendedPlan.Unmapped.Count(u => !u.IsActive),
            TypedColumns = typed.Count == 0 ? null : [.. typed.Select(i => i.NewValue is null ? i.Path : $"{i.Path} {i.NewValue}")],
            MonthsToMark = toMark.Count == 0 ? null : toMark,
        };

        return new PlannedMigration(
            dto, plan, foreignKeys, extendedPlan.Remap with { CollectionMappingIds = collectionPlan.RemapIds }, lookup.Rows,
            lockedSheets, differentBindings, assignmentConflicts, yearTransition, readFill, headerMonths)
        {
            PiCells = pi,
            DifferenceColumns = SourceColumnsOf(anchorFill, plan),
        };

        // Asked at the most once: for the approved months that would change, and for those that will get a mark.
        async Task<IReadOnlyList<VersionMigrationBinding>> BindingsAsync(CancellationToken token)
            => bindingsOfBoth ??= await store.ListBindingsAsync(source.Id, target.Id, token).ConfigureAwait(false);

        // Asked only in a project with an approved month.
        async Task<ApprovedMarkQuestion> MovedNumbersAsync(CancellationToken token)
            => MovedNumbers.Of(
                    projectId, from, to, plan, scope.LockedSheetRefs ?? [], range.PeriodKeys,
                    closed ?? await periods.FindClosedMonthsAsync(scope.DocumentIds, range.PeriodKeys, token).ConfigureAwait(false),
                    fillers, [.. LostColumns(lostOverrides, plan)], await BindingsAsync(token).ConfigureAwait(false))
                with { TemplateId = target.TemplateId, Documents = scope.DocumentIds, TargetHasNoApproval = target.WorkflowMode == WorkflowMode.None };
    }

    /// <summary>Kind of a report item: a column with numbers of people that the next load of the source may replace after the move; the number is the cells.</summary>
    internal const string TypedNotRecognisedKind = "TypedNotRecognised";

    /// <summary>Code of the warning that explains <see cref="TypedNotRecognisedKind"/> and says what to do.</summary>
    internal const string TypedNotRecognisedWarning = "typedNumbersNotRecognised";

    /// <summary>Code of the warning that a calculation is still owed: it may mark approved months the list does not name.</summary>
    internal const string CalculationOwedWarning = "calculationOwed";

    /// <summary>Code of the warning that the months differ in more cells than the list has for this reader.</summary>
    internal const string MoreDifferencesWarning = "moreDifferences";

    /// <summary>Submitted or approved sheets the move reaches are in months the reader does not see.</summary>
    private const string MoreLockedSheetsWarning = "moreLockedSheets";

    /// <summary>F342: cells lose their PI source; the items of the kinds of <see cref="CellBindingCarryPlan"/> name them.</summary>
    private static readonly VersionMigrationWarning PiSourcesLost = new("piSourcesLost", "documents.migrateWarnPiSourcesLost");

    /// <summary>The address of a source is only for those who may see the sources.</summary>
    private static bool SeesSources(AccessProfile? reader)
        => reader is not null
           && (PermissionCheck.IsGranted(reader, Integration.ListDataSourcesHandler.Permission)
               || PermissionCheck.IsGranted(reader, Integration.SaveDataSourceHandler.Permission));

    /// <summary>
    /// F342: the bindings go along in the transaction of the move. Another move may have changed the picture since the plan: a cell that turns out to lose its
    /// source only now is added to the report, so that it is never lost without a word.
    /// </summary>
    private async Task<(CellBindingCarryPlan Carried, DocumentVersionMigrationDto Dto)> CarryPiCellsAsync(
        int projectId, int sourceVersionId, int targetVersionId, PlannedMigration planned, DocumentVersionMigrationDto dto, AccessProfile mover, CancellationToken ct)
    {
        if (piCells is null)
        {
            return (CellBindingCarryPlan.None, dto);
        }

        var carried = await piCells.ApplyAsync(
            projectId, await metadata.GetAsync(sourceVersionId, ct).ConfigureAwait(false), await metadata.GetAsync(targetVersionId, ct).ConfigureAwait(false),
            planned.Plan, mover.UserId, ct).ConfigureAwait(false);
        var late = carried.Lost.Except(planned.PiCells.Lost).ToList();
        return late.Count == 0
            ? (carried, dto)
            : (carried, dto with
            {
                Items = [.. CellBindingCarryPlan.ItemsOf(late, SeesSources(mover)), .. dto.Items],
                Warnings = [.. (dto.Warnings ?? []).Where(w => w.Code != PiSourcesLost.Code), PiSourcesLost],
            });
    }

    /// <summary>
    /// F190: a number typed into a cell that only the new version connects to a source stays, as when a cell is connected by hand (D-603): the move marks
    /// it as manual. One command says whether there is such a cell; the numbers of all documents are marked in one. ⛔ In the transaction of the move:
    /// after it a load may write at once, and a mark that failed would be lost without a trace.
    /// </summary>
    private async Task KeepTypedNumbersAsync(
        int projectId, int sourceVersionId, int targetVersionId, VersionMigrationPlan plan, bool yearTransition, int userId, CancellationToken ct)
    {
        if (humanCells is null)
        {
            return;
        }

        var bound = TypedNumberDoubts.NewBindings(
            await store.ListCellBindingsAsync(sourceVersionId, targetVersionId, ct).ConfigureAwait(false), plan, targetVersionId);
        if (bound.Count > 0)
        {
            await humanCells.KeepHumanCellsOfProjectAsync(
                projectId, [.. bound.Select(b => new ConvertedCellTarget(b.BindingId, b.TableDefId, b.ColumnDefId, b.RowKey))],
                yearTransition ? plan.MonthColumns : null, Ecr.Application.Sources.CellBindings.CreateCellBindingsHandler.ManualReason, userId, clock.UtcNow, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F183: the columns whose numbers can no longer be told from those of the source after the move (<see cref="TypedNumberDoubts"/>), and those with cells
    /// that only the new version connects to a source. Two commands for a project without renames; the journal is read only when a column is in doubt or
    /// newly connected, in one command for all documents.
    /// </summary>
    private async Task<IReadOnlyList<VersionMigrationItem>> TypedNotRecognisedAsync(
        int projectId, TemplateVersionSnapshot from, TemplateVersionSnapshot to, int sourceVersionId, TemplateVersion targetVersion, VersionMigrationPlan plan,
        CancellationToken ct)
    {
        var targetVersionId = targetVersion.Id;
        var byMonth = plan.MonthColumns.Select(c => c.SourceColumnDefId).ToHashSet();
        // The move marks the numbers of these cells except in a submitted or approved month. A version without approval has none, so none is left to name.
        IReadOnlyList<NewlyBoundCell> bound = targetVersion.WorkflowMode == WorkflowMode.None
            ? []
            : TypedNumberDoubts.NewlyBound(
                await store.ListCellBindingsAsync(sourceVersionId, targetVersionId, ct).ConfigureAwait(false), plan, targetVersionId);
        var boundColumns = bound.Select(b => b.SourceColumnId).ToHashSet();
        var history = await store.ReadColumnHistoryAsync(
            projectId, sourceVersionId,
            [.. plan.ColumnRenames.SelectMany(r => new[] { r.FromColumnDefId, r.ToColumnDefId }).Concat(byMonth).Concat(boundColumns).Distinct().Order()], ct).ConfigureAwait(false);
        var entries = TypedNumberDoubts.Find(
            history, plan.ColumnRenames, plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId), byMonth,
            sourceVersionId, targetVersionId, TypedNumberDoubts.EntriesFollowRenames, boundColumns);

        // F187: with the whole path of the project kept, and that of this move, the load knows every entry; what is left are the cells newly connected.
        if (entries.Any(e => e.InDoubt) && versionPath is not null && VersionPathRecord.Fits(plan)
            && (await versionPath.ReadStartAsync(projectId, sourceVersionId, ct).ConfigureAwait(false)).IsKnown)
        {
            entries = [.. entries.Where(e => boundColumns.Contains(e.SourceColumnId)).Select(e => e with { InDoubt = false })];
        }

        if (entries.Count == 0)
        {
            return [];
        }

        // An interrupted move has left a part of the months in their new columns: the number is looked for there too.
        var months = plan.MonthColumns.ToLookup(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var numbers = await store.CountTypedNumbersInDoubtAsync(
            projectId, plan.FromPeriodKey,
            [.. entries.SelectMany(e => e.TargetColumnId is null ? months[e.SourceColumnId].Select(id => e with { TargetColumnId = id }) : [e])],
            bound, to.YearLayout, ct).ConfigureAwait(false);
        var before = PathsOf(from);
        var after = PathsOf(to);
        var target = plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        return
        [
            .. numbers.Where(n => before.ContainsKey(n.Key))
                .Select(n => new VersionMigrationItem(
                    before[n.Key], TypedNotRecognisedKind, ChangeClass.Presentation, n.Value,
                    NewValue: target.TryGetValue(n.Key, out var id) && after.TryGetValue(id, out var path) && path != before[n.Key] ? $"→ {path}" : null))
                .OrderBy(i => i.Path, StringComparer.Ordinal),
        ];

        static Dictionary<int, string> PathsOf(TemplateVersionSnapshot version)
            => version.Sheets.SelectMany(s => s.Tables.SelectMany(t => t.Columns.Select(c => (c.Id, Path: $"{s.Code}.{t.Code}.{c.Code}"))))
                .DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.Path);
    }

    /// <summary>Refusal: the move would replace an entry in the header of a document with approved months.</summary>
    internal const string HeaderEntryApprovedRefusal = "headerEntryApproved";

    /// <summary>
    /// Готує вхід планувальника з мап запиту: читає значення шапки (один запит), перевіряє, що старі записи з
    /// вихідного довідника, і придатність нових (як <c>ECR-HDR-4223</c>). Без мап — нічого не читає.
    /// </summary>
    /// <remarks>
    /// Ціль, якої нема в парі версій або чий довідник не змінився, мовчки пропускається (<c>applied = false</c>):
    /// одну й ту саму мапу можна подавати на кожен проєкт. Пари, чий старий запис ніде не вжито, ігноруються.
    /// </remarks>
    private async Task<LookupPrepared> PrepareLookupAsync(
        int projectId, TemplateVersionSnapshot from, TemplateVersionSnapshot to,
        IReadOnlyList<VersionMigrationLookupRemap>? remaps, CancellationToken ct)
    {
        if (remaps is null || remaps.Count == 0)
        {
            return new LookupPrepared(null, [], []);
        }

        var sourceFields = from.HeaderFields.Where(f => !f.IsDeleted).ToDictionary(f => f.Code, StringComparer.Ordinal);
        var targetFields = to.HeaderFields.Where(f => !f.IsDeleted).ToDictionary(f => f.Code, StringComparer.Ordinal);

        var notApplied = new List<LookupRemapReportItem>();
        var applied = new List<(VersionMigrationLookupRemap Remap, HeaderFieldDef Source, HeaderFieldDef Target)>();
        foreach (var remap in remaps)
        {
            var code = remap.Target.Code;
            if (sourceFields.TryGetValue(code, out var src) && targetFields.TryGetValue(code, out var dst)
                && src.LookupRegistryDefId is not null && dst.LookupRegistryDefId is not null
                && src.LookupRegistryDefId != dst.LookupRegistryDefId)
            {
                applied.Add((remap, src, dst));
                continue;
            }

            notApplied.Add(new LookupRemapReportItem(
                remap.Target, Applied: false, MappedValues: 0, UnmappedValues: 0, MappedEntries: 0, UnmappedEntries: 0,
                UnmappedEntryIds: [], UnmappedTruncated: false, TargetNotUsable: []));
        }

        if (applied.Count == 0)
        {
            return new LookupPrepared(new VersionMigrationLookupInput(new Dictionary<int, LookupRemapField>()), [], notApplied);
        }

        var rows = await store
            .ListHeaderLookupValuesAsync(
                projectId, [.. applied.Select(a => a.Source.Id)], VersionMigrationLookupRemaps.MaxHeaderValues, ct)
            .ConfigureAwait(false);
        if (rows.Count > VersionMigrationLookupRemaps.MaxHeaderValues)
        {
            throw VersionMigrationLookupRemaps.Invalid(
                $"Значень шапки в мапованих полях більше за {VersionMigrationLookupRemaps.MaxHeaderValues}.");
        }

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Проєкт переносу зник під блоком.");
        var windowStart = project.PeriodStart;
        var windowEndExclusive = project.PeriodEnd.AddDays(1);

        var standings = (await registries
                .FindEntryStandingsAsync(
                    [.. applied.SelectMany(a => a.Remap.Mappings).SelectMany(p => new[] { p.From, p.To }).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(s => s.Id);

        // PRMG: знімок груп оновлюється лише при незбігу реєстру (мапи між звичайними довідниками - без резолвера).
        await Permits.Groups.LookupTargetMatcher.EnsureFreshOnMismatchAsync(
            groups,
            applied.SelectMany(a => a.Remap.Mappings.SelectMany(m => new[]
            {
                (a.Source.LookupRegistryDefId, standings.TryGetValue(m.From, out var o) ? o.RegistryDefId : 0),
                (a.Target.LookupRegistryDefId, standings.TryGetValue(m.To, out var n) ? n.RegistryDefId : 0),
            })),
            ct).ConfigureAwait(false);

        var fields = new Dictionary<int, LookupRemapField>();
        foreach (var (remap, src, dst) in applied)
        {
            // ⛔ Старий запис мусить належати ВИХІДНОМУ довіднику поля (будь-якого стану): мапа з чужого довідника
            // не повинна вдавати покриття. Перевіряються всі пари, у тому числі ті, що нічого не покривають.
            foreach (var pair in remap.Mappings)
            {
                if (!standings.TryGetValue(pair.From, out var old)
                    || !Permits.Groups.LookupTargetMatcher.Belongs(groups, null, src.LookupRegistryDefId, old.RegistryDefId))
                {
                    throw VersionMigrationLookupRemaps.Invalid(
                        $"Мапа Lookup поля «{src.Code}»: запис {pair.From} не належить довіднику вихідної версії.");
                }
            }

            var fieldRows = rows.Where(r => r.HeaderFieldDefId == src.Id).ToList();
            var used = fieldRows
                .Where(r => r.EntryId is not null)
                .GroupBy(r => r.EntryId!.Value)
                .ToDictionary(g => g.Key, g => (long)g.Count());
            var mappings = remap.Mappings.ToDictionary(p => p.From, p => p.To);

            var unusable = new Dictionary<long, string>();
            foreach (var entryId in used.Keys.Where(mappings.ContainsKey))
            {
                var newId = mappings[entryId];
                var reason = NotUsableReason(
                    standings.GetValueOrDefault(newId), dst.LookupRegistryDefId!.Value, windowStart, windowEndExclusive, groups);
                if (reason is not null)
                {
                    unusable[newId] = reason;
                }
            }

            fields[src.Id] = new LookupRemapField(
                src.Code, mappings, used, fieldRows.Count(r => r.EntryId is null), unusable);
        }

        return new LookupPrepared(new VersionMigrationLookupInput(fields), rows, notApplied);
    }

    /// <summary>
    /// Чому запис нового довідника не можна покласти в шапку; <c>null</c> — придатний. Те саме правило, що
    /// <c>EnsureLookupEntriesUsableAsync</c> (<c>ECR-HDR-4223</c>): активний, не видалений, чинний бодай один день
    /// вікна проєкту.
    /// </summary>
    private static string? NotUsableReason(
        RegistryEntryStanding? standing, int registryDefId, DateOnly windowStart, DateOnly windowEndExclusive,
        Permits.Groups.ILookupTargetResolver? groups)
        => standing is null ? "missing"
            : !Permits.Groups.LookupTargetMatcher.Belongs(groups, null, registryDefId, standing.RegistryDefId) ? "foreign"
            : standing.IsDeleted ? "deleted"
            : !standing.IsActive ? "inactive"
            : !new Ecr.Domain.ValueObjects.ValidityWindow(standing.ValidFrom, standing.ValidTo)
                .OverlapsSegment(windowStart, windowEndExclusive) ? "notValidInWindow"
            : null;

    /// <summary>Розподіл поданих/затверджених пар «аркуш × період» на перенесені без змін і зачеплені планом.</summary>
    /// <param name="Carried">Carried over without a change.</param>
    /// <param name="Affected">Refused, for either reason below; a month with both is counted once.</param>
    /// <param name="Items">The list for the person, the affected ones first.</param>
    /// <param name="Truncated">The list was cut.</param>
    /// <param name="Touched">The version changes the sheet, or the move writes into this month.</param>
    /// <param name="MonthsChanged">The month would show another value (<see cref="LockedMonthsChangeRefusal"/>).</param>
    private sealed record LockedClassification(
        int Carried, int Affected, IReadOnlyList<LockedSheetItem> Items, bool Truncated, int Touched, int MonthsChanged);

    /// <summary>
    /// Refusal: the move would change a value a submitted or approved month shows. In a year template a non-month value is shared by
    /// all months, so nothing has to be written into the month itself (owner, 22.12: an approved month never changes by itself).
    /// </summary>
    internal const string LockedMonthsChangeRefusal = "lockedMonthsChange";

    /// <summary>Kind of a report item: a column a submitted or approved month would show with another value; the number is the months.</summary>
    internal const string LockedMonthValueKind = "LockedMonthValue";

    /// <summary>How many columns the refusal names; the preview lists them all.</summary>
    private const int NamedColumns = 3;

    /// <summary>
    /// The months of <see cref="LockedMonthsChangeRefusal"/>. Without a submitted or approved sheet nothing is read.
    /// </summary>
    /// <returns>The changes, and the sheets that read a late column (<see cref="VersionMigrationPlan.LateColumnReaders"/>).</returns>
    private async Task<(LockedMonthChanges? Changes, IReadOnlyList<(int ColumnDefId, int SheetDefId)> LateReaders)> FindLockedMonthChangesAsync(
        VersionMigrationScope scope, VersionMigrationPlan plan, VersionMigrationAnchorFill fill, TemplateVersion source, TemplateVersion target,
        TemplateVersionSnapshot to, IReadOnlyList<int> periodKeys, Func<CancellationToken, Task<IReadOnlyList<VersionMigrationBinding>>> bindingsOfBoth,
        CancellationToken ct)
    {
        // A version without submission and approval has only old states: they hold nothing, and nobody could return such a month to work.
        if (scope.LockedSheetRefs is not { Count: > 0 } states || source.WorkflowMode == WorkflowMode.None)
        {
            return (null, []);
        }

        var bindings = await bindingsOfBoth(ct).ConfigureAwait(false);
        var otherBindings = VersionMigrationBindings.ChangedColumns(bindings, plan.Columns);

        // The next calculation of the first month writes the result of another binding, and every formula that reads the column: the same
        // as a changed formula. Only the shared columns, a column of a month keeps its month.
        var shared = to.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Where(c => !c.IsMonthColumn).Select(c => c.Id).ToHashSet();
        plan = plan with
        {
            SharedFormulaColumnIds = plan.SharedFormulaColumnIds
                .Concat(VersionMigrationBindings.AddedColumns(bindings, plan.Columns, to, [.. plan.Tables.Values]))
                .Concat(otherBindings.Where(shared.Contains)).ToHashSet(),
        };

        // The graph is needed where the recalculation or the first month can change a shared value, and in every layout to know which other
        // sheets read a late column.
        var yearTarget = target.Layout == TemplateLayout.YearWithMonthColumns;
        var needsGraph = plan.LateColumns.Count > 0
                         || (yearTarget && (plan.SharedFormulaColumnIds.Count > 0 || fill.LockedChanges.Count > 0));
        IReadOnlyList<FormulaDependency> dependencies = [];
        SharedColumnMethodologies? methodologies = null;
        if (needsGraph)
        {
            dependencies = await templates.ListFormulaDependenciesAsync(target.Id, ct).ConfigureAwait(false);
            var tables = to.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToList();
            var outputs = tables.SelectMany(t => t.Columns)
                .Where(c => !c.IsDeleted && !c.IsMonthColumn && c.DataType == CellDataType.Calculated).Select(c => c.Id).ToHashSet();
            if (yearTarget && outputs.Count > 0 && scripts is not null)
            {
                methodologies = new SharedColumnMethodologies(
                    await scripts.GetReadersOfTablesAsync([.. tables.Select(t => t.Code).Distinct(StringComparer.OrdinalIgnoreCase)], ct)
                        .ConfigureAwait(false),
                    await scripts.GetDependencyEdgesAsync(ct).ConfigureAwait(false),
                    [.. bindings.Where(b => outputs.Contains(b.ColumnDefId)).Select(b => (b.ColumnDefId, b.MethodologyId))]);
            }
        }

        var hidden = plan.HiddenColumns.Count == 0 && plan.AddedColumns.Count == 0
            ? []
            : await store.ListHiddenValuesAsync(
                [.. states.Where(s => string.Equals(s.Status, nameof(DocumentStatus.Approved), StringComparison.Ordinal)).Select(s => s.DocumentId).Distinct()],
                plan.HiddenColumns, plan.AddedColumns, plan.FromPeriodKey, ct).ConfigureAwait(false);

        var graph = new SharedColumnGraph(to, dependencies, methodologies);
        var changes = LockedMonthChanges.Find(
            states, plan, graph, fill.LockedChanges, yearTarget, otherBindings, hidden,
            yearSource: source.Layout == TemplateLayout.YearWithMonthColumns, periodKeys);
        var late = plan.LateColumns.Select(c => c.ColumnDefId).ToHashSet();
        return (changes,
        [
            .. plan.LateColumns.SelectMany(c => graph.ReaderSheets(c.ColumnDefId).Where(s => s != c.SheetDefId).Order().Select(s => (c.ColumnDefId, s))),
            .. graph.ReadByLateAlone(late).OrderBy(p => p.ColumnDefId).ThenBy(p => p.SheetDefId),
        ]);
    }

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): пари «документ × аркуш ВИХІДНОЇ версії × період якоря», куди пише крок якоря (таблиця
    /// цільової версії → її аркуш → аркуш-джерело за мапою аркушів плану). Подана/затверджена така пара — зачеплена (LP-32).
    /// </summary>
    private static HashSet<(long DocumentId, int SheetDefId, int PeriodKey)> AnchorWrittenSheets(
        VersionMigrationAnchorFill fill, VersionMigrationPlan plan, TemplateVersionSnapshot to)
    {
        if (fill.Targets is not { Count: > 0 } targets)
        {
            return [];
        }

        var targetSheetOfTable = to.Sheets.SelectMany(s => s.Tables.Select(t => (t.Id, SheetId: s.Id)))
            .ToDictionary(x => x.Id, x => x.SheetId);
        return SourceSheetsOf(
            targets.Where(t => targetSheetOfTable.ContainsKey(t.TableDefId))
                .Select(t => (t.DocumentId, targetSheetOfTable[t.TableDefId], t.PeriodKey)),
            plan);
    }

    /// <summary>The same months with the sheet of the SOURCE version, as the states of the sheets are kept until the move ends.</summary>
    private static HashSet<(long DocumentId, int SheetDefId, int PeriodKey)> SourceSheetsOf(
        IEnumerable<(long DocumentId, int TargetSheetDefId, int PeriodKey)> months, VersionMigrationPlan plan)
    {
        var sources = plan.Sheets.ToLookup(p => p.Value, p => p.Key);
        return [.. months.SelectMany(m => sources[m.TargetSheetDefId].Select(source => (m.DocumentId, source, m.PeriodKey)))];
    }

    /// <summary>Differences of the bindings of the two versions as they are now.</summary>
    private async Task<IReadOnlyList<VersionMigrationBindingDifference>> DifferencesAsync(
        int sourceVersionId, int targetVersionId, VersionMigrationPlan plan, CancellationToken ct)
        => bindings is null
            ? []
            : VersionMigrationBindingDifferences.Find(
                await metadata.GetAsync(sourceVersionId, ct).ConfigureAwait(false),
                await metadata.GetAsync(targetVersionId, ct).ConfigureAwait(false), plan,
                await bindings.ListActiveBindingsAsync(sourceVersionId, ct).ConfigureAwait(false),
                await bindings.ListActiveBindingsAsync(targetVersionId, ct).ConfigureAwait(false));

    /// <summary>
    /// Differences that were not there when the move was planned. The others were judged then: a difference that alters no locked month
    /// (<see cref="LockedMonthChanges"/>) does not stop the move.
    /// </summary>
    private static IReadOnlyList<VersionMigrationBindingDifference> LaterDifferences(
        IReadOnlyList<VersionMigrationBindingDifference> now, PlannedMigration planned)
    {
        var known = planned.BindingDifferences.ToHashSet();
        return [.. now.Where(d => planned.LockedSheets.Contains(d.SourceSheetDefId) && !known.Contains(d))];
    }

    /// <summary>
    /// The same comparison in the transaction that switches the version: bindings can be changed while the data is being moved. The move then
    /// stays unfinished; it goes on when the bindings are equal again. Only for the approvals that read the present bindings.
    /// </summary>
    /// <returns>The bindings differ on some sheet, so the months have to be calculated again.</returns>
    /// <remarks>
    /// No sheet is submitted or approved in between: the project is being moved, so the sheets of the plan are still the ones.
    /// ⚠ The versions of the template are not locked here, so a binding saved between this check and the commit is not prevented: the save of
    /// a binding takes the version first and the sheets then, the opposite order. The look after the commit names it in the log
    /// (<see cref="VersionMigrationBindingDifferences.LogLateChangesAsync"/>).
    /// </remarks>
    private async Task<bool> RequireSameBindingsAsync(
        int sourceVersionId, int targetVersionId, PlannedMigration planned, CancellationToken ct)
    {
        var now = await DifferencesAsync(sourceVersionId, targetVersionId, planned.Plan, ct).ConfigureAwait(false);
        var different = LaterDifferences(now, planned);
        if (different.Count == 0)
        {
            return now.Count > 0;
        }

        var columns = VersionMigrationBindingDifferences.Columns(different, NamedBindingDifferences);
        throw new ConcurrencyConflictException(
            ErrorCodes.DocumentSubmitted,
            $"The bindings of {different.Count} columns were changed while the data was being moved ({columns}): the move is not finished.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.migrateBindingsChanged",
                ["count"] = different.Count.ToString(CultureInfo.InvariantCulture),
                ["columns"] = columns,
            });
    }

    /// <summary>How many columns the refusal names: one line of text; the preliminary check lists all of them.</summary>
    private const int NamedBindingDifferences = 3;

    private static LockedClassification ClassifyLocked(
        VersionMigrationScope scope, VersionMigrationPlan plan, TemplateVersionSnapshot from,
        HashSet<(long DocumentId, int SheetDefId, int PeriodKey)> anchorWritten,
        IReadOnlySet<LockedMonth> changedMonths)
    {
        if (scope.LockedSheets == 0)
        {
            return new LockedClassification(0, 0, [], Truncated: false, Touched: 0, MonthsChanged: 0);
        }

        // Сховище без переліку (обгортка в тесті): кількість відома, а що саме — ні, тож усе вважається зачепленим
        // і перенос відмовляє, як до LP-32.
        if (scope.LockedSheetRefs is null)
        {
            return new LockedClassification(0, scope.LockedSheets, [], Truncated: false, Touched: scope.LockedSheets, MonthsChanged: 0);
        }

        var codes = from.Sheets.ToDictionary(s => s.Id, s => s.Code.ToString());
        var touched = plan.TouchedSheets;
        bool Touched(VersionMigrationLockedSheet l)
            => !plan.Sheets.ContainsKey(l.SheetDefId) || touched.Contains(l.SheetDefId)
               || anchorWritten.Contains((l.DocumentId, l.SheetDefId, l.PeriodKey));

        bool Changed(VersionMigrationLockedSheet l) => changedMonths.Contains(new LockedMonth(l.DocumentId, l.SheetDefId, l.SheetCopyId, l.PeriodKey));

        var items = scope.LockedSheetRefs
            .Select(l => new LockedSheetItem(
                l.DocumentId,
                (codes.GetValueOrDefault(l.SheetDefId) ?? string.Create(CultureInfo.InvariantCulture, $"#{l.SheetDefId}"))
                    + (l.CopyOrdinal is { } copy ? string.Create(CultureInfo.InvariantCulture, $" ({copy})") : string.Empty),
                l.PeriodKey,
                l.Status,
                Affected: Touched(l) || Changed(l)))
            .ToList();

        var affected = items.Count(i => i.Affected);

        // Спершу зачеплені (вони — причина відмови), далі решта; стеля — щоб звіт на тисячах пар не роздувався.
        var listed = items
            .OrderByDescending(i => i.Affected)
            .ThenBy(i => i.SheetCode, StringComparer.Ordinal)
            .ThenBy(i => i.PeriodKey)
            .ThenBy(i => i.DocumentId)
            .Take(MaxLockedItems)
            .ToList();

        return new LockedClassification(
            items.Count - affected, affected, listed, items.Count > MaxLockedItems,
            scope.LockedSheetRefs.Count(Touched), scope.LockedSheetRefs.Count(Changed));
    }

    /// <summary>✎ V-7: ручні значення (D-461), що зникли б, на поданих/затверджених парах «документ × аркуш × період».</summary>
    /// <param name="Marks">Скільки позначок лежить на таких парах.</param>
    /// <param name="Items">Самі пари (≤ <c>MaxLockedItems</c>), <c>Affected = true</c>.</param>
    /// <param name="Sheets">How many pairs there are, also those the list leaves out.</param>
    internal sealed record LockedOverrideClassification(int Marks, IReadOnlyList<LockedSheetItem> Items, int Sheets);

    /// <summary>
    /// ✎ V-7: які з позначок <paramref name="lost"/> (колонки ВИХІДНОЇ версії) лежать на поданих/затверджених парах
    /// <paramref name="lockedRefs"/>. Копії аркуша зараховуються разом з оригіналом: <see cref="VersionMigrationLockedSheet"/>
    /// не несе <c>SheetCopyId</c> (консервативно, як <see cref="ClassifyLocked"/>).
    /// </summary>
    internal static LockedOverrideClassification LockedOverrideTouches(
        IReadOnlyList<ProjectFormulaOverride> lost, TemplateVersionSnapshot from,
        IReadOnlyList<VersionMigrationLockedSheet>? lockedRefs)
    {
        if (lost.Count == 0 || lockedRefs is not { Count: > 0 })
        {
            return new LockedOverrideClassification(0, [], 0);
        }

        var lockedStatus = lockedRefs
            .GroupBy(l => (l.DocumentId, l.SheetDefId, l.PeriodKey))
            .ToDictionary(g => g.Key, g => g.First().Status);
        var sheetOfTable = from.Sheets
            .SelectMany(s => s.Tables.Select(t => (TableId: t.Id, SheetId: s.Id)))
            .ToDictionary(x => x.TableId, x => x.SheetId);
        var codes = from.Sheets.ToDictionary(s => s.Id, s => s.Code.ToString());

        var marks = 0;
        var pairs = new Dictionary<(long DocumentId, int SheetDefId, int PeriodKey), string>();
        foreach (var mark in lost)
        {
            if (!from.ColumnsById.TryGetValue(mark.Address.ColumnDefId, out var column)
                || !sheetOfTable.TryGetValue(column.TableDefId, out var sheetId))
            {
                continue;
            }

            var key = (mark.DocumentId, sheetId, mark.Address.PeriodKey.Value);
            if (lockedStatus.TryGetValue(key, out var status))
            {
                marks++;
                pairs.TryAdd(key, status);
            }
        }

        var items = pairs
            .Select(p => new LockedSheetItem(
                p.Key.DocumentId,
                codes.GetValueOrDefault(p.Key.SheetDefId)
                    ?? string.Create(CultureInfo.InvariantCulture, $"#{p.Key.SheetDefId}"),
                p.Key.PeriodKey,
                p.Value,
                Affected: true))
            .OrderBy(i => i.SheetCode, StringComparer.Ordinal)
            .ThenBy(i => i.PeriodKey)
            .ThenBy(i => i.DocumentId)
            .Take(MaxLockedItems)
            .ToList();

        return new LockedOverrideClassification(marks, items, pairs.Count);
    }

    private async Task<TemplateVersion> RequireTargetAsync(
        int sourceVersionId, int targetVersionId, bool tolerateSame, CancellationToken ct)
    {
        var target = await versions.FindAsync(targetVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Версії шаблону {targetVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = targetVersionId.ToString(CultureInfo.InvariantCulture),
                });

        if (target.Id == sourceVersionId)
        {
            return tolerateSame ? target : throw SameVersion(target.Id);
        }

        var sourceTemplate = await templates.FindTemplateOfVersionAsync(sourceVersionId, ct).ConfigureAwait(false);
        if (sourceTemplate is null || sourceTemplate.Id != target.TemplateId)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Версія {target.Version} належить іншому шаблону: документ переноситься лише між версіями свого шаблону.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.migrateOtherTemplate",
                    ["versionId"] = targetVersionId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // Чернетка ще змінюється (перенесені дані опинилися б на структурі,
        // яку завтра переправлять), виведена з обігу — вже не для нових даних.
        if (target.Status != TemplateVersionStatus.Published)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Переносити можна лише на опубліковану версію; версія {target.Version} у стані {target.Status}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.migrateTargetNotPublished",
                    ["version"] = target.Version,
                    ["status"] = target.Status.ToString(),
                });
        }

        return target;
    }

    private static BusinessRuleException SameVersion(int versionId)
        => new(
            ErrorCodes.TemplateInvalid,
            $"Документ уже на версії {versionId}: переносити нема куди.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.migrateSameVersion",
                ["versionId"] = versionId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>The first columns of <see cref="LockedMonthValueKind"/> as text: <c>GAS.T1.C2, GAS.T1.C5 (+3)</c>.</summary>
    private static string? DescribeColumns(IReadOnlyList<VersionMigrationItem> items)
        => DescribeNames([.. items.Where(i => string.Equals(i.Kind, LockedMonthValueKind, StringComparison.Ordinal)).Select(i => i.Path)]);

    private static string? DescribeNames(IReadOnlyList<string> names)
        => names.Count == 0
            ? null
            : string.Join(", ", names.Take(NamedColumns))
              + (names.Count > NamedColumns ? string.Create(CultureInfo.InvariantCulture, $" (+{names.Count - NamedColumns})") : string.Empty);

    /// <summary>A column without a month of the old version with its columns by month of the new one.</summary>
    private static Dictionary<int, IReadOnlyList<int>> MonthColumnMap(VersionMigrationPlan plan)
        => plan.MonthColumns.GroupBy(c => c.SourceColumnDefId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)[.. g.Select(c => c.TargetColumnDefId)]);

    /// <summary>The months by the names of the sheets: <c>Gas: 01.2026; Gas (2): 03.2026</c>.</summary>
    private static LocalizedText DescribeLocked(
        IReadOnlyCollection<LockedSheetItem> items, IReadOnlyDictionary<string, LocalizedText> names, PeriodKind? kind)
    {
        var labels = new Dictionary<string, LocalizedText>(StringComparer.Ordinal);
        foreach (var code in items.Select(i => i.SheetCode).Distinct(StringComparer.Ordinal))
        {
            var end = code.IndexOf(" (", StringComparison.Ordinal);
            if (names.GetValueOrDefault(end < 0 ? code : code[..end]) is { } name)
            {
                labels[code] = end < 0 ? name : new LocalizedText(name.Values.ToDictionary(v => v.Key, v => v.Value + code[end..]));
            }
        }

        return DependentMonthsRule.Describe([.. items.Select(i => (i.SheetCode, i.PeriodKey))], labels, kind);
    }

    /// <summary>
    /// The report for one reader: a submitted or approved sheet is listed with its month only when the reader sees that sheet in that month
    /// of that document, and a difference of the months with the months in which he sees the cell. The numbers and the reasons of a refusal stay,
    /// and a warning says that there are more differences, or more sheets.
    /// </summary>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="dto">The whole report.</param>
    /// <param name="differenceColumns"><see cref="PlannedMigration.DifferenceColumns"/>.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<(DocumentVersionMigrationDto Dto, bool AnyHidden)> SeenByAsync(
        AccessProfile profile, DocumentVersionMigrationDto dto, IReadOnlyList<IReadOnlyList<int>> differenceColumns, CancellationToken ct)
    {
        dto = await EntriesSeenAsync(
            profile, await DifferencesSeenAsync(profile, dto, differenceColumns, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        dto = await MarksSeenAsync(profile, dto, ct).ConfigureAwait(false);
        IReadOnlyList<LockedSheetItem> all = [.. dto.LockedSheetItems ?? [], .. dto.LockedOverrideItems ?? []];
        if (all.Count == 0 || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return (dto, false);
        }

        var seen = (await SeenItemsAsync(profile, all, ct).ConfigureAwait(false)).ToHashSet();
        if (seen.Count == all.Distinct().Count())
        {
            return (dto, false);
        }

        var anyHidden = all.Any(i => i.Affected && !seen.Contains(i));
        return (dto with
            {
                Warnings = anyHidden
                    ? [.. dto.Warnings ?? [], new VersionMigrationWarning(MoreLockedSheetsWarning, "documents.migrateWarnMoreLockedSheets")]
                    : dto.Warnings,
                LockedSheetItems = dto.LockedSheetItems is null ? null : [.. dto.LockedSheetItems.Where(seen.Contains)],
                LockedOverrideItems = dto.LockedOverrideItems is null ? null : [.. dto.LockedOverrideItems.Where(seen.Contains)],
            }, anyHidden);
    }

    /// <summary>The approved months to be marked, by sheet: those the reader sees, and the number of all.</summary>
    private async Task<DocumentVersionMigrationDto> MarksSeenAsync(AccessProfile profile, DocumentVersionMigrationDto dto, CancellationToken ct)
    {
        if (dto.MonthsToMark is not { Count: > 0 } all)
        {
            return dto;
        }

        var seen = await SeenItemsAsync(
            profile, [.. all.Select(m => new LockedSheetItem(m.DocumentId, m.SheetCode, m.PeriodKey, nameof(DocumentStatus.Approved), Affected: false))], ct)
            .ConfigureAwait(false);
        return dto with
        {
            ApprovedMarkMonths = all.Count,
            ApprovedMarks =
            [
                .. seen.GroupBy(m => (m.DocumentId, m.SheetCode))
                    .Select(g => new ApprovedMarkItem(g.Key.DocumentId, g.Key.SheetCode, [.. g.Select(m => m.PeriodKey).Distinct().Order()]))
                    .OrderBy(m => m.DocumentId)
                    .ThenBy(m => m.SheetCode, StringComparer.Ordinal)
                    .Take(MaxLockedItems),
            ],
        };
    }

    /// <summary>The columns of the new version in which a typed number goes.</summary>
    private static IEnumerable<int> LostColumns(List<ProjectFormulaOverride> lost, VersionMigrationPlan plan)
    {
        var columns = lost.Select(m => m.Address.ColumnDefId).ToHashSet();
        return plan.Columns.Where(c => columns.Contains(c.SourceColumnDefId)).Select(c => c.TargetColumnDefId)
            .Union(plan.MonthColumns.Where(c => columns.Contains(c.SourceColumnDefId)).Select(c => c.TargetColumnDefId));
    }

    /// <summary>
    /// The entries of registries in the differences, by name. Of a registry closed for the reader nothing is told: neither a value nor that the cell differs.
    /// </summary>
    private async Task<DocumentVersionMigrationDto> EntriesSeenAsync(AccessProfile profile, DocumentVersionMigrationDto dto, CancellationToken ct)
    {
        var ids = (dto.NonMonthConflicts ?? []).SelectMany(c => c.Values).Select(v => v.RegistryEntryId).OfType<long>().ToHashSet();
        if (ids.Count == 0)
        {
            return dto;
        }

        // An entry that isn't found has no registry to ask about, so it is not told either.
        var names = (await registries.FindEntriesByIdsAsync(ids, ct).ConfigureAwait(false))
            .Where(e => !Registries.RegistryAccess.IsDeniedIn(profile, e.RegistryDefId, dto.ProjectId))
            .ToDictionary(e => e.Id, e => (Name: e.DisplayL10n.Get(currentUser.Language) is { Length: > 0 } name ? name : e.Code, e.Code));
        var seen = dto.NonMonthConflicts!.Where(c => c.Values.All(v => v.RegistryEntryId is not { } id || names.ContainsKey(id)))
            .Select(c => c with { Values = [.. c.Values.Select(v => v.RegistryEntryId is { } id ? v with { Value = Told(c, id) } : v)] })
            .ToList();

        // Two entries of one name are told apart by the code: otherwise the cell would look the same in both months.
        string Told(NonMonthConflictItem cell, long id)
            => cell.Values.Any(v => v.RegistryEntryId is { } other && other != id && names[other].Name == names[id].Name)
                ? $"{names[id].Name} ({names[id].Code})"
                : names[id].Name;

        return seen.Count == dto.NonMonthConflicts!.Count
            ? dto with { NonMonthConflicts = seen }
            : dto with
            {
                NonMonthConflicts = seen.Count == 0 ? null : seen,
                Warnings =
                [
                    .. (dto.Warnings ?? []).Where(w => w.Code != MoreDifferencesWarning),
                    new VersionMigrationWarning(MoreDifferencesWarning, "documents.migrateWarnMoreDifferences"),
                ],
            };
    }

    /// <summary>
    /// The differences with the values of the months the reader sees. A cell stays in the list only while two of those values differ:
    /// a difference is one between months he sees. A column that is not known is not shown.
    /// </summary>
    private async Task<DocumentVersionMigrationDto> DifferencesSeenAsync(
        AccessProfile profile, DocumentVersionMigrationDto dto, IReadOnlyList<IReadOnlyList<int>> columns, CancellationToken ct)
    {
        if (dto.NonMonthConflicts is not { Count: > 0 } all || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return dto;
        }

        var scopes = await access.ReadScopesAsync(profile, [.. all.Select(c => c.DocumentId).Distinct()], ct).ConfigureAwait(false);
        var seen = new List<NonMonthConflictItem>(all.Count);
        var anyHidden = false;
        for (var i = 0; i < all.Count; i++)
        {
            var item = all[i];
            var sources = i < columns.Count ? columns[i] : [];
            List<NonMonthConflictValue> values = scopes.TryGetValue(item.DocumentId, out var scope) && sources.Count > 0
                ? [.. item.Values.Where(v => new PeriodKey(v.PeriodKey) is { IsValid: true } month && sources.All(scope.InPeriod(month).CanReadColumn))]
                : [];
            anyHidden |= values.Count < item.Values.Count;
            if (values.Select(v => v.Value).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                seen.Add(values.Count == item.Values.Count ? item : item with { Values = values });
            }
        }

        return anyHidden
            ? dto with
            {
                NonMonthConflicts = seen.Count == 0 ? null : seen,
                Warnings = [.. dto.Warnings ?? [], new VersionMigrationWarning(MoreDifferencesWarning, "documents.migrateWarnMoreDifferences")],
            }
            : dto;
    }

    /// <summary>Of sheets with their months, those the reader sees; the limits of all documents are read once.</summary>
    private async Task<IReadOnlyList<LockedSheetItem>> SeenItemsAsync(
        AccessProfile profile, IReadOnlyList<LockedSheetItem> items, CancellationToken ct)
    {
        if (items.Count == 0 || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return items;
        }

        var scopes = await access.ReadScopesAsync(profile, [.. items.Select(i => i.DocumentId).Distinct()], ct).ConfigureAwait(false);
        return
        [
            .. items.Where(i => scopes.TryGetValue(i.DocumentId, out var scope)
                && new PeriodKey(i.PeriodKey).IsValid
                && scope.InPeriod(new PeriodKey(i.PeriodKey)).CanReadSheetCode(NamedMonths.SheetCodeOf(i.SheetCode))),
        ];
    }

    /// <summary>
    /// Whether every value a month would show anew stands in a column the version adds. A shared one refuses nothing where the approval holds
    /// its bindings, so these are columns of a month with a result, or approvals from before the bindings were held.
    /// </summary>
    private static bool OnlyNewColumns(IReadOnlyList<VersionMigrationItem> items)
    {
        var added = items.Where(i => string.Equals(i.Kind, "Added", StringComparison.Ordinal)).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
        var shown = items.Where(i => string.Equals(i.Kind, LockedMonthValueKind, StringComparison.Ordinal)).ToList();
        return shown.Count > 0 && shown.All(i => added.Contains(i.Path));
    }

    private static void ThrowIfRefused(
        DocumentVersionMigrationDto dto, IReadOnlyList<string> foreignKeys, IReadOnlyList<string>? renameConflicts = null,
        bool acceptGuardedOverwrite = false, long lookupGuardedValues = 0, int assignmentConflicts = 0,
        IReadOnlyList<VersionMigrationMonthLinkConflict>? monthLinkConflicts = null, IReadOnlyDictionary<string, LocalizedText>? sheetNames = null,
        IReadOnlyList<string>? unboundResults = null, bool anyHidden = false, PeriodKind? kind = null)
    {
        // ACC-OW: значення під новою формулою за згодою не «змінюють тлумачення» — у відмові лишається решта.
        var guardedValues = acceptGuardedOverwrite ? dto.GuardedValues - (dto.GuardedOverwritable ?? 0L) : dto.GuardedValues;

        // Частина guarded, що лишилась через мапу Lookup без повного покриття: її називає окрема причина.
        var otherGuardedValues = guardedValues - lookupGuardedValues;

        if (dto.Refusals.Contains("projectArchived") || dto.Refusals.Contains("sheetsLocked")
            || dto.Refusals.Contains(LockedMonthsChangeRefusal) || dto.Refusals.Contains("lockedOverridesLost"))
        {
            // Подане чи затверджене стосувалося СТАРОЇ структури, і зачепити його
            // переносом означало б видати чуже затвердження за нове. Спершу
            // повернути аркуші в роботу. (LP-32: незачеплені переносяться без змін.)
            // ✎ V-7: те саме для ручних значень (D-461), які перенос зняв би на поданому/затвердженому аркуші.
            // Пріоритет ключа: архів > структура (sheetsLocked) > ручні значення; `refusals` несе всі причини.
            var messageKey = dto.Refusals.Contains("projectArchived")
                ? "err.ECR-DOC-0409.migrateProjectArchived"
                : dto.Refusals.Contains("sheetsLocked")
                    ? "err.ECR-DOC-0409.migrateSheetsLocked"
                    : dto.Refusals.Contains(LockedMonthsChangeRefusal)
                        ? OnlyNewColumns(dto.Items) ? "err.ECR-DOC-0409.migrateLockedNewCalculated" : "err.ECR-DOC-0409.migrateLockedMonths"
                        : "err.ECR-DOC-0409.migrateLockedOverrides";
            throw new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted,
                messageKey switch
                {
                    "err.ECR-DOC-0409.migrateProjectArchived" => "Проєкт архівовано: документи архівного проєкту не переносяться.",
                    "err.ECR-DOC-0409.migrateSheetsLocked" =>
                        $"Перенос зачепив би подані або затверджені аркуші: {dto.LockedSheetsAffected}. Спершу поверніть їх у роботу.",
                    "err.ECR-DOC-0409.migrateLockedMonths" =>
                        $"The move would change values that submitted or approved periods show: {NamedMonths.WithHidden(DependentMonthsRule.Describe((dto.LockedSheetItems ?? []).Where(i => i.Affected).Select(i => (i.SheetCode, i.PeriodKey)), kind), anyHidden)}. Return them to work first.",
                    "err.ECR-DOC-0409.migrateLockedNewCalculated" =>
                        $"Approved periods would show a number nobody approved in new columns: {DescribeColumns(dto.Items)}. Return the periods to work first, or add the results from the next year on.",
                    _ => "Перенос зняв би ручні значення замість формул на поданих або затверджених аркушах: значень "
                         + $"{dto.LockedOverridesLost}, аркушів {dto.LockedOverrideSheets ?? 0}. Спершу поверніть їх у роботу.",
                },
                new Dictionary<string, object?>
                {
                    // The numbers are those of the whole move; when the person does not see all of its sheets, the text says that and who can look.
                    ["messageKey"] = !anyHidden ? messageKey : messageKey switch
                    {
                        "err.ECR-DOC-0409.migrateSheetsLocked" => "err.ECR-DOC-0409.migrateSheetsLockedMore",
                        "err.ECR-DOC-0409.migrateLockedMonths" => "err.ECR-DOC-0409.migrateLockedMonthsMore",
                        "err.ECR-DOC-0409.migrateLockedNewCalculated" => "err.ECR-DOC-0409.migrateLockedNewCalculatedMore",
                        "err.ECR-DOC-0409.migrateLockedOverrides" => "err.ECR-DOC-0409.migrateLockedOverridesMore",
                        _ => messageKey,
                    },

                    // ⚠ `lockedSheets` — параметр тексту повідомлення: з LP-32 це кількість ЗАЧЕПЛЕНИХ аркушів
                    // (раніше — усіх поданих); перенесені без змін у відмову не входять.
                    ["lockedSheets"] = (dto.Refusals.Contains("projectArchived") ? dto.LockedSheets : dto.LockedSheetsAffected)
                        .ToString(CultureInfo.InvariantCulture),
                    ["lockedSheetsAffected"] = dto.LockedSheetsAffected.ToString(CultureInfo.InvariantCulture),
                    ["lockedSheetsCarried"] = dto.LockedSheetsCarried.ToString(CultureInfo.InvariantCulture),

                    // ⚠ Лише коди аркушів, періоди й статуси: без імен користувачів і значень.
                    ["lockedSheetItems"] = dto.LockedSheetItems is { Count: > 0 } lockedItems
                        ? lockedItems.Where(i => i.Affected).Take(MaxLockedItems)
                            .Select(i => string.Create(CultureInfo.InvariantCulture, $"{i.SheetCode}|{i.PeriodKey}|{i.Status}"))
                            .ToList()
                        : null,

                    // The same sheets and months for the text: GAS: 01.2026, 03.2026; GAS (2): 03.2026.
                    ["months"] = dto.LockedSheetItems is null
                        ? null
                        : NamedMonths.WithHidden(
                            DependentMonthsRule.Describe(dto.LockedSheetItems.Where(i => i.Affected).Select(i => (i.SheetCode, i.PeriodKey)), kind), anyHidden),

                    // In the sentence the sheets have their names (MessageNames.SheetMonths), a copy with its number.
                    ["sheetMonths"] = dto.LockedSheetItems is null
                        ? null
                        : NamedMonths.WithHidden(
                            DescribeLocked([.. dto.LockedSheetItems.Where(i => i.Affected)], sheetNames ?? new Dictionary<string, LocalizedText>(), kind), anyHidden),

                    // Codes of the first columns, for the text; no values.
                    ["columns"] = DescribeColumns(dto.Items),

                    // ✎ V-7: лише кількість і коди аркушів / періоди / статуси, без значень.
                    ["lockedOverrides"] = dto.LockedOverridesLost?.ToString(CultureInfo.InvariantCulture),
                    ["lockedOverrideSheets"] = (dto.LockedOverrideSheets ?? 0).ToString(CultureInfo.InvariantCulture),
                    ["lockedOverrideItems"] = dto.LockedOverrideItems is { Count: > 0 } overrideItems
                        ? overrideItems
                            .Select(i => string.Create(CultureInfo.InvariantCulture, $"{i.SheetCode}|{i.PeriodKey}|{i.Status}"))
                            .ToList()
                        : null,
                    ["refusals"] = dto.Refusals,
                });
        }

        if (dto.Refusals.Count == 0)
        {
            return;
        }

        // ⛔ ФВ-7.5 + ФВ-7.3: режим — це і є стратегія міграції. Зміна, для
        // якої в обраного режиму стратегії немає, — неповна операція (422), а
        // не конфлікт стану: `ECR-SCHM-0422` саме про це.
        throw new BusinessRuleException(
            ErrorCodes.GuardedChangeWithoutStrategy,
            $"Режим {dto.Mode} не переносить ці зміни: {string.Join(", ", dto.Refusals)}. " +
            $"Втратилося б значень: {dto.LostValues}, змінило б тлумачення: {guardedValues}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = dto.Refusals.Contains("structural")
                    ? "err.ECR-SCHM-0422.migrateStructural"
                    : dto.Refusals.Contains("renameConflict")
                    ? "err.ECR-SCHM-0422.migrateRenameConflict"
                    : monthLinkConflicts is { Count: > 0 }
                    ? "err.ECR-SCHM-0422.migrateMonthLinkConflict"
                    : dto.Refusals.Contains("lookupValuesNotMapped") && dto.LostValues == 0 && otherGuardedValues == 0
                        ? "err.ECR-SCHM-0422.migrateLookupNotMapped"
                    : dto.Refusals.Contains("lookupLockedDocuments") && dto.LostValues == 0 && otherGuardedValues == 0
                        ? "err.ECR-SCHM-0422.migrateLookupLockedDocuments"
                    : dto.Refusals.Contains("grantsNotMapped") && dto.LostValues == 0 && guardedValues == 0
                        ? "err.ECR-SCHM-0422.migrateGrantsNotMapped"
                        : dto.Refusals.Contains("bindingsNotMapped") && dto.LostValues == 0 && guardedValues == 0
                            ? "err.ECR-SCHM-0422.migrateBindingsNotMapped"
                            : dto.Refusals.Contains("methodologyKeysNotMapped") && dto.LostValues == 0 && guardedValues == 0
                                ? "err.ECR-SCHM-0422.migrateMethodologyKeysNotMapped"
                                : dto.Refusals.Contains("mappingsNotMapped") && dto.LostValues == 0 && guardedValues == 0
                                    ? "err.ECR-SCHM-0422.migrateMappingsNotMapped"
                                    : dto.Refusals.Contains("sheetCopiesNotMapped")
                                        ? "err.ECR-SCHM-0422.migrateSheetCopiesNotMapped"
                                        : dto.Refusals.Contains("assignmentsConflict")
                                            ? "err.ECR-SCHM-0422.migrateAssignmentsConflict"
                                            : dto.Refusals.Contains("nonMonthConflict") && dto.LostValues == 0 && guardedValues == 0
                                                ? dto.Warnings?.Any(w => w.Code == MoreDifferencesWarning) == true
                                                    ? "err.ECR-SCHM-0422.migrateNonMonthConflictMore"
                                                    : "err.ECR-SCHM-0422.migrateNonMonthConflict"
                                                : "err.ECR-SCHM-0422.migrateDataLoss",
                ["lostValues"] = dto.LostValues.ToString(CultureInfo.InvariantCulture),
                ["lockedDocumentCount"] = dto.LockedDocumentCount > 0
                    ? dto.LockedDocumentCount.Value.ToString(CultureInfo.InvariantCulture)
                    : null,
                ["guardedValues"] = guardedValues.ToString(CultureInfo.InvariantCulture),
                ["mode"] = dto.Mode.ToString(),
                ["refusals"] = dto.Refusals,
                ["blockedGrantCount"] = dto.BlockedGrantCount?.ToString(CultureInfo.InvariantCulture),
                ["bindings"] = DescribeNames(unboundResults ?? []),
                ["methodologyKeys"] = foreignKeys.Count > 0 ? foreignKeys : null,
                ["methodologyKeyList"] = foreignKeys.Count > 0 ? MessageNames.Listed(foreignKeys) : null,
                ["mappingsUnmapped"] = dto.MappingsUnmapped > 0
                    ? dto.MappingsUnmapped.ToString(CultureInfo.InvariantCulture)
                    : null,
                ["mappingColumns"] = dto.MappingsUnmappedKeys is { Count: > 0 } ? dto.MappingsUnmappedKeys : null,
                ["mappingList"] = dto.MappingsUnmappedKeys is { Count: > 0 } unmapped
                    ? MessageNames.Listed(unmapped, dto.MappingsUnmapped)
                    : null,
                // ⚠ Лише коди шаблону (шлях → цільовий код); значень і документів тут немає.
                ["renameConflicts"] = renameConflicts is { Count: > 0 } ? renameConflicts : null,

                // months-by-data: the first pair of columns by name in the message, all pairs as data (template codes only).
                ["first"] = monthLinkConflicts?.Select(c => c.First).FirstOrDefault(),
                ["second"] = monthLinkConflicts?.Select(c => c.Second).FirstOrDefault(),
                ["name"] = monthLinkConflicts?.Select(c => c.Name).FirstOrDefault(),
                ["month"] = monthLinkConflicts is { Count: > 0 } ? monthLinkConflicts[0].Month.ToString(CultureInfo.InvariantCulture) : null,
                ["conflictCount"] = monthLinkConflicts is { Count: > 0 }
                    ? monthLinkConflicts.Count.ToString(CultureInfo.InvariantCulture)
                    : null,
                ["monthLinkConflicts"] = monthLinkConflicts is { Count: > 0 }
                    ? monthLinkConflicts.Select(c => string.Create(
                            CultureInfo.InvariantCulture, $"{c.First}|{c.Second}|{c.Name}|{c.Month}"))
                        .ToList()
                    : null,
                // ✎ LAND-YEAR L3: немісячні колонки зі значеннями без місячних цілей у річній версії (лише шляхи шаблону).
                ["monthColumnsUnmapped"] = dto.MonthColumnsUnmapped is { Count: > 0 } ? dto.MonthColumnsUnmapped : null,
                // ✎ LAND-YEAR L3 (B-static): адреси немісячних комірок, де місяці не згодні (лише коди шаблону й ключ рядка;
                // значення — у звіті сухого прогону, доступному тому самому адміністратору шаблону).
                ["nonMonthConflicts"] = dto.NonMonthConflicts is { Count: > 0 } conflicts
                    ? conflicts.Select(c => string.Create(
                            CultureInfo.InvariantCulture, $"{c.DocumentId}|{c.SheetCode}.{c.TableCode}.{c.ColumnCode}|{c.RowKey}"))
                        .ToList()
                    : null,
                // D-10-b: лише КІЛЬКІСТЬ передач, що зіткнулися б із наявними (без виконавців і зрізів).
                ["assignmentConflicts"] = assignmentConflicts > 0
                    ? assignmentConflicts.ToString(CultureInfo.InvariantCulture)
                    : null,
            });
    }
}
