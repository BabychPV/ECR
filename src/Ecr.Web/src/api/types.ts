import type { components } from './schema';

/**
 * DTO клієнта — **псевдоніми згенерованих типів**, а не їхня копія.
 *
 * ⚠ До цього файл був дослівним перекладом `02-contracts.md` §10 руками
 * (Q-017): доки `schema.d.ts` була заглушкою, іншого способу не було. Тепер
 * схема генерується з живого OpenAPI (`npm run api:types`), і ручний переклад
 * став **другим джерелом істини**: перше поле, додане на сервері, розійшлося б
 * із ним мовчки, а `tsc` лишався б зеленим — типи ж узгоджені самі з собою.
 *
 * ⛔ Тому тут немає жодного власного оголошення полів. Модуль існує лише щоб
 * коротко називати те, що вже описано: `components['schemas']['TableSliceDto']`
 * у сотні місць читалося б гірше і спокушало б написати «свій маленький тип».
 */
type Schemas = components['schemas'];

/**
 * Опис колонки для клієнта.
 *
 * ⚠ `unitSymbol` і `defaultValue` приходять із сервера порожніми там, де їх
 * немає: порожня комірка бере значення саме з `defaultValue` колонки (ФВ-3.8),
 * і підставляти сюди щось власне означало б показати число, якого в документі
 * немає.
 */
export type ColumnDto = Schemas['ColumnDto'];

/**
 * Оформлення колонки, задане автором шаблону (директива registry-lookup /
 * cell-style, PR B2) — підмножина `StyleDef`, яку читає жива сітка.
 * `ColumnDto.style` — `null`, якщо `ColumnDef.StyleId` не задано.
 */
export type CellStyleDto = Schemas['CellStyleDto'];

/** Користувацьке оформлення комірки в зрізі (`TableSliceDto.cellStyles`). */
export type CellFormatDto = Schemas['CellFormatDto'];

/** Зміна оформлення однієї комірки в `PATCH …/cell-styles`. */
export type CellStyleChange = Schemas['CellStyleChange'];

/** Область «рядки × колонки» в `PATCH …/cell-styles` (`scope`). */
export type CellStyleScope = Schemas['CellStyleScope'];

/** Відповідь `PATCH …/cell-styles` (`deniedCells` — часткова відмова області `scope`). */
export type PatchCellStylesResponse = Schemas['PatchCellStylesResponse'];

/** Тіло `PATCH …/cell-styles`. */
export type PatchCellStylesRequest = Schemas['PatchCellStylesRequest'];

/**
 * Рядок зі значеннями; ключ у `cells` — код колонки.
 *
 * ⚠ Присутній ключ зі значенням `null` — **явна порожнеча**; відсутній ключ —
 * «не заповнювали» (R-B4). Це різні наміри користувача, і `Record` зберігає
 * різницю рівно тому, що не перетворює відсутність на `null`.
 */
export type RowDto = Schemas['RowDto'];

/**
 * Зріз таблиці для grid.
 *
 * ⚠ Порожні комірки **не передаються** — клієнт бере `defaultValue` з опису
 * колонки (ФВ-3.8). Зріз 500×60 із явними порожнечами важив би вчетверо
 * більше за той самий зріз із даними.
 */
export type TableSliceDto = Schemas['TableSliceDto'];
/** ✎ perf-doc93: компактний зріз (`GET …/tables/{id}/compact`); розгортає `features/grid/sliceFetch.ts`. */
export type CompactTableSliceDto = Schemas['CompactTableSliceDto'];
/** doc-server-paging PR 1: a page of rows (`GET …/rows?from&count&rowset`, `POST …/rows/by-keys`). */
export type CompactRowsPageDto = Schemas['CompactRowsPageDto'];
export type LostReferenceRowsDto = Schemas['LostReferenceRowsDto'];
export type TablePagingDto = Schemas['TablePagingDto'];

/**
 * Зміна однієї комірки. Три різні операції (R-B4): значення — записати;
 * `value: null` — стерти; `isEmpty: true` — явна порожнеча; поле відсутнє в
 * запиті — не чіпати.
 */
export type PatchCell = Schemas['PatchCell'];

/**
 * Пакетна зміна комірок.
 *
 * ⛔ Часткове застосування заборонене: конфлікт у будь-якому рядку відхиляє
 * **весь** батч (B04 §2.3).
 */
export type PatchCellsRequest = Schemas['PatchCellsRequest'];

/** Одне зауваження перевірки (`POST/GET …/validate…`) — несе `blocksSave`. */
export type ValidationFindingDto = Schemas['ValidationFindingDto'];

/** Результат пакетної зміни; несе нові `RowVersion` кожного зачепленого рядка. */
export type PatchCellsResponse = Schemas['PatchCellsResponse'];

/**
 * Конфлікт паралельного редагування.
 *
 * ⚠ Приходить у `extensions2.conflicts` при `ECR-CELL-0409`. «Перезаписати
 * мовчки» не є опцією: користувач має побачити, чия правка і яка саме.
 *
 * ⛔ **Тут стояло рукописне оголошення** з приміткою «у згенерованій схемі
 * цього типу немає». Примітка була неправдою: тип є і в
 * `contracts/openapi.snapshot.json`, і в `schema.d.ts` — його тягне в документ
 * `ImportPreview.conflicts`, звичайне тіло відповіді. Рукописна копія тим
 * часом жила власним життям: сервер уже зробив `theirUser`/`theirChangedAt`
 * необов'язковими (`BE-06`), а копія обіцяла `string`, тобто компілятор
 * дозволяв би читати їх без перевірки на `null`. Псевдонім згенерованого типу
 * такої розбіжності не має за побудовою.
 */
export type CellConflictDto = Schemas['CellConflictDto'];

/**
 * Скільки розбіжних комірок НЕ вмістилося в `conflicts` (`BE-06`).
 *
 * ⚠ Сервер обрізає перелік на сотні й кладе решту лічильником у
 * `extensions2.moreConflicts` — РЯДКОМ, як і решту чисел у розширеннях.
 */
export const MoreConflictsExtension = 'moreConflicts';

// ─────────────────────────────────────────────────────────────────────────────
// Решта DTO екранів. Усі — псевдоніми згенерованих типів.
//
// ⛔ Власних `interface …Dto` в екранах більше немає. До аудиту (`A7-05`)
// кожен екран оголошував свою форму «за здоровим глуздом», і жодна не
// збігалася з сервером: реєстри чекали `name`, сервер віддавав `nameL10n`;
// методології чекали `version`, сервер віддавав `versionNumber`; безпека
// чекала `login` і `roles`, яких немає взагалі. Екрани відкривалися
// порожніми, і `tsc` був зелений — типи узгоджені самі з собою.
// ─────────────────────────────────────────────────────────────────────────────

/** Профіль поточного користувача з ефективними правами. */
export type CurrentUserDto = Schemas['CurrentUserDto'];

/** Документ у переліку; зведеного статусу немає за побудовою (D-93). */
export type DocumentSummary = Schemas['DocumentSummary'];

/** Сторінка документів. */
export type DocumentPage = Schemas['PagedResultOfDocumentSummary'];

/** Екземпляр таблиці документа разом з аркушем, якому він належить. */
export type DocumentTableDto = Schemas['DocumentTableDto'];

/** What opens a document whose link names no month: the month, the calendar, the card and the tables of that month. */
export type DocumentOpeningDto = Schemas['DocumentOpeningDto'];

/** Шаблон у переліку. */
export type TemplateSummary = Schemas['TemplateSummary'];

/** Сторінка шаблонів. */
export type TemplatePage = Schemas['PagedResultOfTemplateSummary'];

/** Версія шаблону в переліку. */
export type TemplateVersionSummary = Schemas['TemplateVersionSummary'];

/** Сторінка версій шаблону. */
export type TemplateVersionPage = Schemas['PagedResultOfTemplateVersionSummary'];

/** Версії одного шаблону в пакетній відповіді `GET /api/v1/templates/versions?ids=` (`BR-07`). */
export type TemplateVersionsForTemplate = Schemas['TemplateVersionsForTemplate'];

/**
 * Картка шаблону разом із лічильником залежних (директива №15, `BE-26`).
 *
 * ⚠ `isActive: false` — шаблон архівований: для НОВИХ документів він більше не
 * пропонується, наявні працюють далі.
 */
export type TemplateCard = Schemas['TemplateCard'];

/** Запит на зміну назви шаблону; коду в ньому немає — він незмінний. */
export type RenameTemplateRequest = Schemas['RenameTemplateRequest'];

/** B151: правило «один документ на проєкт» шаблону. */
export type SetTemplateDocumentPolicyRequest = Schemas['SetTemplateDocumentPolicyRequest'];

/** Структура версії шаблону: аркуші, таблиці, колонки. */
export type TemplateStructureDto = Schemas['TemplateStructureDto'];
export type PeriodPolicyDto = Schemas['PeriodPolicyDto'];
export type CreatePeriodPolicyRequest = Schemas['CreatePeriodPolicyRequest'];
export type UpdatePeriodPolicyRequest = Schemas['UpdatePeriodPolicyRequest'];
export type ChangeProjectTimeZoneRequest = Schemas['ChangeProjectTimeZoneRequest'];
export type ApprovalRouteDto = Schemas['ApprovalRouteDto'];
export type AffectedRolesResponse = Schemas['AffectedRolesResponse'];
export type AffectedStepsResponse = Schemas['AffectedStepsResponse'];
export type AccessMatrixDto = Schemas['AccessMatrixDto'];
export type AccessMatrixCellDto = Schemas['AccessMatrixCellDto'];

/** Зв'язок між таблицями версії (`ФВ-2.12`). */
export type TableRelationDto = Schemas['TableRelationDto'];

/**
 * Зв'язки версії разом із відповіддю на «чи можна їх правити».
 *
 * ⛔ Конверт, а не масив. Механізм опційний, тому версія без жодного зв'язку —
 * найчастіший випадок, і саме на ньому масив нічого не сказав би про стан
 * версії. `isEditable` рахує СЕРВЕР: клієнт, який виводив би це зі `status`,
 * тримав би другу копію правила «опублікована незмінна» (`ФВ-7.1`).
 */
export type TableRelationsDto = Schemas['TableRelationsDto'];

/** Вид зв'язку між таблицями. */
export type TableRelationKind = Schemas['TableRelationKind'];

/** Запис зв'язку між таблицями чернетки. */
export type SaveTableRelationRequest = Schemas['SaveTableRelationRequest'];

/**
 * Запис аркуша чернетки (`ФВ-2.1`) — тіло `PUT …/sheets/{code}`.
 *
 * ⛔ Перший вертикальний зріз авторства структури шаблону через API: до
 * цього аркуш, таблицю, колонку чи рядок міг завести лише офлайновий
 * генератор тестових даних.
 */
export type SaveSheetDefRequest = Schemas['SaveSheetDefRequest'];

/** Тіло запиту `PUT .../sheets/{sheetCode}/tables/{code}` (`W5.1`). */
export type SaveTableDefRequest = Schemas['SaveTableDefRequest'];

/**
 * Правило валідації таблиці (W5.4, продовження `ФВ-2.1` на
 * `ValidationRule`) — тіло й відповідь `PUT …/tables/{tableId}/validation-rules/{code}`.
 */
export type ValidationRuleDto = Schemas['ValidationRuleDto'];
export type SaveValidationRuleRequest = Schemas['SaveValidationRuleRequest'];
export type ValidationSeverity = Schemas['ValidationSeverity'];

/**
 * Правило доступу до періоду (`ФВ-2.15`, W5.4). Три дії, а не PUT-за-кодом:
 * сутність не має природного коду (`periodAccessRule.ts`).
 */
export type PeriodAccessRuleDto = Schemas['PeriodAccessRuleDto'];
export type CreatePeriodAccessRuleRequest = Schemas['SavePeriodAccessRuleRequest'];
export type UpdatePeriodAccessRuleRequest = Schemas['UpdatePeriodAccessRuleRequest'];
export type PeriodAccessRuleKind = Schemas['PeriodAccessRuleKind'];
export type OutOfWindowBehavior = Schemas['OutOfWindowBehavior'];
export type RowKind = Schemas['RowKind'];

/** Довідник. */
export type RegistryDefDto = Schemas['RegistryDefDto'];
/** Відомості про ціль Lookup за id (`GET /registries/by-id/{id}`): поточна ціль, якої немає в переліку. */
export type RegistryTargetDto = Schemas['RegistryTargetDto'];
export type RegistrySourceKind = Schemas['RegistrySourceKind'];

/** Запис довідника. */
export type RegistryEntryDto = Schemas['RegistryEntryDto'];

/**
 * Звіт імпорту записів довідника з CSV (`BE-24`).
 *
 * ⚠ Відповідь ЗАВЖДИ 200: помилки рядків — дані для того, хто імпортує, а не
 * HTTP-відмова. `applied` — єдине поле, що каже, чи справді щось записано
 * (`!dryRun && errors.length === 0`); рахувати це на клієнті заново означало б
 * тримати другу копію правила «усе-або-нічого», яку сервер уже застосував.
 */
export type RegistryEntryImportReport = Schemas['RegistryEntryImportReport'];

/**
 * Повний опис довідника для конструктора (`ФВ-8.12`).
 *
 * ⛔ Не те саме, що `RegistryDefDto`. Той описує довідник у ПЕРЕЛІКУ — назва,
 * ознаки, поля; цей везе ще й зв'язки, правила і мапінг, тобто три запити до
 * трьох різних схем. Один тип на обидва випадки означав би або три зайві
 * запити на кожне відкриття переліку, або три порожні масиви в ньому — і
 * порожнеча в переліку не відрізнялася б від «правил немає».
 */
export type RegistryDefinitionDto = Schemas['RegistryDefinitionDto'];

/** Правило цілісності довідника — один із чотирьох видів (`H-10`). */
export type RegistryRuleDto = Schemas['RegistryRuleDto'];

/** Запис історії опису довідника. */
export type RegistryHistoryEntryDto = Schemas['RegistryHistoryEntryDto'];

/** Поле у формі збереження опису. */
export type RegistryFieldSaveDto = Schemas['RegistryFieldSaveDto'];

/** Правило у формі збереження опису. */
export type RegistryRuleSaveDto = Schemas['RegistryRuleSaveDto'];

/** Запит на збереження опису довідника. */
export type SaveRegistryDefinitionDto = Schemas['SaveRegistryDefinitionDto'];

/** Заведення довідника з нуля: код, назва, темпоральність — без жодного поля. */
export type CreateRegistryDto = Schemas['CreateRegistryDto'];

/** Методологія з версіями. */
export type MethodologyDto = Schemas['MethodologyDto'];

/**
 * Версія методології в конфігураторі — **включно з чернетками**.
 *
 * ⛔ Не те саме, що `MethodologyVersionDto`. Той описує чинні версії, і
 * `effectiveFrom` у ньому обов'язковий; у чернетки вікна дії немає взагалі.
 * Один тип на два переліки означав би, що версія без дати потрапляє туди, де
 * за датою вибирають, чим рахувати період (`ФВ-13.3`).
 */
export type MethodologyDraftVersionDto = Schemas['MethodologyDraftVersionDto'];

/** Формула версії методології. */
export type MethodologyFormulaDto = Schemas['MethodologyFormulaDto'];

/** Створення версії-чернетки: порожньої або як клон наявної. */
export type CreateMethodologyVersionRequest = Schemas['CreateMethodologyVersionRequest'];


/**
 * Методологія-контейнер у конфігураторі — **без** версій.
 *
 * ⛔ Не те саме, що `MethodologyDto`. Той віддає перелік для РОЗРАХУНКУ і за
 * побудовою містить лише методології з опублікованою версією: щойно заведена
 * в ньому не з'являється взагалі.
 */
export type MethodologySummaryDto = Schemas['MethodologySummaryDto'];

/** Заведення методології з нуля: код, назва, природа, група. */
export type CreateMethodologyRequest = Schemas['CreateMethodologyRequest'];

/** Природа методології: обирається правилом, зашита в модуль або бібліотека. */
export type MethodologyKind = Schemas['MethodologyKind'];



/** Правило відбору рядків документа (`ФВ-13.3`). */
export type MethodologyRuleDto = Schemas['MethodologyRuleDto'];

/** Запис правила відбору рядків. */
export type SaveMethodologyRuleRequest = Schemas['SaveMethodologyRuleRequest'];



/** Критичність незаповненої обов'язкової вхідної колонки: блокує чи попереджає. */
export type RequiredInputSeverity = Schemas['RequiredInputSeverity'];

/** Обов'язкова вхідна колонка методології (директива «обов'язкові вхідні колонки методології»). */
export type MethodologyRequiredInputDto = Schemas['MethodologyRequiredInputDto'];

/** ✎ D-578: виведені обов'язкові входи версії — поля, які читає скрипт (лише читання), з винятком методолога. */
export type DerivedRequiredInputsDto = Schemas['DerivedRequiredInputsDto'];

/** Запис обов'язкової вхідної колонки. */
export type SaveMethodologyRequiredInputRequest = Schemas['SaveMethodologyRequiredInputRequest'];



/** Тест золотого набору версії (`ФВ-13.7`). */
export type MethodologyTestCaseDto = Schemas['MethodologyTestCaseDto'];

/** Запис тесту золотого набору. */
export type SaveMethodologyTestCaseRequest = Schemas['SaveMethodologyTestCaseRequest'];

/** Зміна режимів обчислення версії-чернетки. */
export type SetMethodologyModesRequest = Schemas['SetMethodologyModesRequest'];

/** Прапор методології «трасувати проміжні кроки» (`D-565`). */
export type MethodologyTraceStepsDto = Schemas['MethodologyTraceStepsDto'];

/** Зміна прапора «трасувати проміжні кроки» (`D-565`). */
export type SetTraceStepsRequest = Schemas['SetTraceStepsRequest'];

/** Методологія після перейменування (ms-rename): одна назва для кожної мови. */
export type MethodologyNameDto = Schemas['MethodologyNameDto'];

/** Нова назва методології (ms-rename); порожня — назвою стає код. */
export type RenameMethodologyRequest = Schemas['RenameMethodologyRequest'];

/** Прив'язка виходу методології до колонки документа (`D-69`). */
export type CalculationBindingDto = Schemas['CalculationBindingDto'];

/** Bindings of a methodology in short: the automatic part in numbers, the rest as lines (ms-bindings-summary). */
export type BindingSummaryDto = Schemas['BindingSummaryDto'];
export type BindingTemplateVersionDto = Schemas['BindingTemplateVersionDto'];
export type BindingIssueDto = Schemas['BindingIssueDto'];
export type BindingCountsDto = Schemas['BindingCountsDto'];
export type BindingState = Schemas['BindingState'];
export type BindingRowDto = Schemas['BindingRowDto'];
export type BindingPageDto = Schemas['PagedResultOfBindingRowDto'];

/** Запис прив'язки виходу до колонки. */
export type SaveCalculationBindingRequest = Schemas['SaveCalculationBindingRequest'];

/** Число, яке дав актуальний прогін розрахунку на документі. */
export type CalculationResultDto = Schemas['CalculationResultDto'];

/** Стан актуального прогону документа за період: рядки без правила розрахунку (D14). */
export type CalculationRunStatusDto = Schemas['CalculationRunStatusDto'];

/** Diff публікації методології: що саме зміниться в числах (`ФВ-9.6`). */
export type MethodologyPublicationDiff = Schemas['MethodologyPublicationDiff'];

/** Рівень драбини виразності версії (`ФВ-9.2`). */
export type CalculationLevel = Schemas['CalculationLevel'];

/** Що повертає формула: число чи текст. */
export type FormulaResultType = Schemas['FormulaResultType'];

/** Роль із оголошеними правами. */
export type RoleView = Schemas['RoleView'];

/**
 * Право з ПОВНОГО каталогу системи — усі, а не лише вже оголошені в
 * наявних ролях (директива №11, T2).
 */
export type PermissionCatalogItem = Schemas['PermissionCatalogItem'];

/** Користувач; ані хеша пароля, ані солі тут немає за побудовою (ФВ-6.11). */
export type UserView = Schemas['UserView'];

/** Сторінка користувачів. */
export type UserPage = Schemas['PagedResultOfUserView'];

/**
 * Звідки взялися (або не взялися) ролі: відповідь на «чому в мене немає
 * доступу» (`H-21`).
 */
export type AccessDiagnosticsView = Schemas['AccessDiagnosticsView'];

/** Календар періодів проєкту. */
export type PeriodCalendarDto = Schemas['PeriodCalendarDto'];

/** Сутність збору зі станом останнього прогону і прогалиною. */
export type SourceEntityStatus = Schemas['SourceEntityStatus'];

/** Стан фонової задачі. */
export type JobStatus = Schemas['JobStatus'];

/** Задача в переліку черги — легша за {@link JobStatus}. */
export type JobSummary = Schemas['JobSummary'];

// ─────────────────────────────────────────────────────────────────────────────
// Тіла запитів.
//
// ⛔ Так само згенеровані. До наскрізного аудиту екрани складали їх
// об'єктними літералами «за здоровим глуздом», і сторож адрес їх не бачив:
// адреса була правильна, а поле — ні. Вхід надсилав `login` замість
// `userName` і отримував 400 на кожну спробу (`A7-09`).
// ─────────────────────────────────────────────────────────────────────────────

/** Сторінка проєктів. */
export type PagedProjects = Schemas['PagedResultOfProjectSummary'];

/** Результат перевірки документа. */
export type ValidationResultResponse = Schemas['ValidationResultResponse'];
/** ✎ perf phase 2: кінець задачі правки, дочеканий сервером, разом зі станом розрахунку (`GET …/jobs/{jobId}/settle`). */
export type JobSettleResponse = Schemas['JobSettleResponse'];
/** ✎ perf phase 2: тиха перевірка після збереження одним запитом (`POST …/revalidate`). */
export type RevalidateRequest = Schemas['RevalidateRequest'];
export type RevalidateResponse = Schemas['RevalidateResponse'];

/** Зміна отримання алертів. */
export type SetAlertsRequest = Schemas['SetAlertsRequest'];

/** Налаштування сеансу: вихід після бездіяльності (D-471). */
export type SessionSettingsView = Schemas['SessionSettingsView'];

/** Зміна налаштувань сеансу (D-471). */
export type SessionSettingsInput = Schemas['SessionSettingsInput'];

/** Каталог рядків інтерфейсу. */
export type UiStringCatalog = Schemas['UiStringCatalog'];

/**
 * Звіт перевірок здоров'я.
 *
 * ⛔ Тепер теж ПСЕВДОНІМ згенерованого типу. `/health/*` — middleware, а не
 * контролер, тому генератор його не бачив, і клієнт описував відповідь руками:
 * чекав `entries` словником, коли сервер писав `checks` масивом. Дашборд
 * відкривався порожнім і виглядав як здорова система (`A7-04`, `A7-36`).
 *
 * Шлях і схема додані в документ окремим трансформером (`D-137`), і `entries`
 * тут — помилка компіляції.
 */
export type HealthReport = Schemas['HealthReportDto'];

/** Локальний вхід. */
export type LocalLoginRequest = Schemas['LocalLoginRequest'];

/** Зміна власного пароля. */
export type ChangePasswordRequest = Schemas['ChangePasswordRequest'];

/** Запит на експорт документа. */
export type ExportRequest = Schemas['ExportRequest'];

/** Запит на застосування імпорту. */
export type ImportApplyRequest = Schemas['ImportApplyRequest'];

/** Подання або затвердження аркуша. */
export type SheetWorkflowRequest = Schemas['SheetWorkflowRequest'];

/** Дія над документом у межах одного періоду: валідація. */
export type DocumentPeriodRequest = Schemas['DocumentPeriodRequest'];

/** Перерахунок документа, або лише одного його аркуша (Q-331). */
export type RecalculateDocumentRequest = Schemas['RecalculateDocumentRequest'];

/** Заміна набору ресурсних грантів ролі. */
export type ReplaceGrantsRequest = Schemas['ReplaceGrantsRequest'];

/** Ресурсний грант ролі. */
export type ResourceGrantDto = Schemas['ResourceGrantDto'];

/** Проєкт у довіднику видачі грантів: лише id, код і назва (D-207 п.2). */
export type GrantableProject = Schemas['GrantableProject'];

/** Публікація версії методології. */
export type PublishMethodologyRequest = Schemas['PublishMethodologyRequest'];

/** Перерахунок усього проєкту (Q-151): null-період — повний рік. */
export type ProjectRecalculationRequest = Schemas['ProjectRecalculationRequest'];

/** Запуск збору з джерела. */
export type CollectRequest = Schemas['CollectRequest'];

// ─────────────────────────────────────────────────────────────────────────────
// Дії, яких в інтерфейсі не було зовсім.
//
// ⛔ Не «нові можливості»: сервер умів їх від Етапу 3, а клієнт не мав до них
// жодної кнопки (`A7-39`). Із сорока дій запису дев'ятнадцять не мали
// споживача, і серед них — затвердження документа: без нього дані не стають
// дійсними (`ФВ-5.14`) і не потрапляють у звіти для регулятора (`ФВ-10.11`).
// ─────────────────────────────────────────────────────────────────────────────

/** Затвердження або відхилення аркуша; при відхиленні причина обов'язкова. */
export type ApproveSheetRequest = Schemas['ApproveSheetRequest'];

/** Повернення аркуша в роботу; причина обов'язкова (`D-67`). */
export type ReopenDocumentRequest = Schemas['ReopenDocumentRequest'];

/** Повернення періоду; причина обов'язкова, `until` обмежує вікно. */
export type ReopenPeriodRequest = Schemas['ReopenPeriodRequest'];

/** Клонування проєкту з попереднього року (`ФВ-1.3`). */
export type CloneProjectRequest = Schemas['CloneProjectRequest'];

/** Фіксація поточного періоду проєкту. */
export type SetCurrentPeriodRequest = Schemas['SetCurrentPeriodRequest'];

/** Створення рядка динамічної таблиці (`ФВ-3.2`). */
export type CreateRowRequest = Schemas['CreateRowRequest'];

/** Створений рядок: ключ і задача формул SHEETNAME нового рядка (`recalculationJobId`). */
export type RowKeyResponse = Schemas['RowKeyResponse'];
export type RowsLeftOutDto = Schemas['RowsLeftOutDto'];

/** Видалення рядка динамічної таблиці (`D3-A`). */
export type DeleteRowResponse = Schemas['DeleteRowResponse'];

/** Перегляд імпорту: зміни, конфлікти, відхилення і токен застосування. */
export type ImportPreview = Schemas['ImportPreview'];

/** Одна зміна в переліку diff імпорту. */
export type ImportChange = Schemas['ImportChange'];

/** Відхилений рядок імпорту з причиною. */
export type ImportRejection = Schemas['ImportRejection'];

/** Рядок, змінений після експорту, який людина свідомо перезаписує (AN-114, D-338). */
export type ImportOverwriteRow = Schemas['ImportOverwriteRow'];
/** fx-import-split-month: a cell of the workbook over a value divided between permits. */
export type ImportSplitCell = Schemas['ImportSplitCell'];

/** Початок сеансу перегляду чужими правами (`ФВ-6.16`). */
export type StartSimulationRequest = Schemas['StartSimulationRequest'];

/** Вікно чинності запису реєстру (`ФВ-8.5`). */
export type SetValidityRequest = Schemas['SetValidityRequest'];

/** Клонування версії шаблону. */
export type CloneVersionRequest = Schemas['CloneVersionRequest'];

/** Публікація версії шаблону; причина обов'язкова (той самий патерн, що й методологія). */
export type PublishVersionRequest = Schemas['PublishVersionRequest'];
export type TemplateConnectionsDto = Schemas['TemplateConnectionsDto'];
export type LeftColumnsDto = Schemas['LeftColumnsDto'];
export type MixedUnitsDto = Schemas['MixedUnitsDto'];
export type TableResultsDto = Schemas['TableResultsDto'];
export type AvailableResultDto = Schemas['AvailableResultDto'];
export type ColumnShownResultDto = Schemas['ColumnShownResultDto'];
export type SetColumnResultRequest = Schemas['SetColumnResultRequest'];

/** Виведення версії шаблону з обігу (`ФВ-7.8`). */
export type DeprecateVersionRequest = Schemas['DeprecateVersionRequest'];

/** Різниця двох версій шаблону разом із кількістю зачеплених документів. */
export type TemplateDiffDto = Schemas['TemplateDiffDto'];

/** Прогін методології без запису результату (`ФВ-13.5`). */
export type SimulateMethodologyRequest = Schemas['SimulateMethodologyRequest'];

/** Результат симуляції: виходи, розбіжність із опублікованим, трасування. */
export type SimulationResultDto = Schemas['SimulationResultDto'];

/** Зміна рядка інтерфейсу (`ФВ-14.9`). */
export type SetUiStringRequest = Schemas['SetUiStringRequest'];

/** Нова ревізія каталогу після зміни рядка. */
export type UiStringRevisionResponse = Schemas['UiStringRevisionResponse'];

/** Нова ревізія презентаційного шару після патча. */
export type PresentationRevisionResponse = Schemas['PresentationRevisionResponse'];

/** Скільки записів зачепила зміна вікна чинності. */
export type AffectedRowsResponse = Schemas['AffectedRowsResponse'];

/** Мова інтерфейсу з реєстру (`ФВ-14.9`). */
export type LanguageDto = Schemas['LanguageDto'];

/** Одиниця вимірювання з довідника. */
export type UnitRef = Schemas['UnitRef'];

/** Запит на конверсію значення між одиницями. */
export type ConvertUnitRequest = Schemas['ConvertUnitRequest'];

/** Запит на заведення нової похідної одиниці (UI-аудит, lane 4). */
export type CreateUnitRequest = Schemas['CreateUnitRequest'];

/** Результат конверсії. */
export type ConvertUnitResponse = Schemas['ConvertUnitResponse'];

/** Сторінка журналу змін. */
export type CellChangePage = Schemas['CellChangePage'];

/**
 * Знахідка перевірки узгодженості (`aud.ConsistencyIssue`).
 *
 * ⚠ `message` приходить УКРАЇНСЬКОЮ і не локалізується: каталог рядків
 * існує для відмов API (`err.*`), не для цього журналу. Екран показує його
 * як є — і це свідоме рішення, а не пропуск.
 */
export type ConsistencyIssue = Schemas['ConsistencyIssueView'];

/**
 * Місце знахідки в структурі — лише коди; `where = null`, коли місце невідоме або
 * читач його не бачить (приховані документи/аркуші).
 */
export type ConsistencyIssueWhere = Schemas['ConsistencyIssueWhere'];

/** Сторінка журналу знахідок. */
export type ConsistencyIssuePage = Schemas['ConsistencyIssuePage'];

/**
 * Колонка у структурі шаблону — з **усіма** мовами заголовка.
 *
 * ⚠ Не `ColumnDto`: та описує колонку в зрізі документа і несе один
 * локалізований рядок. Редактор презентації має бачити всі переклади, інакше
 * правка англійського підпису стирала б решту (`ФВ-7.2`).
 */
export type TemplateColumnDto = Schemas['TemplateColumnDto'];

/** Аркуш у структурі версії. */
export type SheetDto = Schemas['SheetDto'];

/** Відповідь `POST …/sheets/{sheetDefId}/copies`: Id копії (`sheetCopyId`) і номер у групі. */
export type SheetCopyCreated = Schemas['SheetCopyCreated'];

/** Тіло `PUT …/sheets/{sheetDefId}/name`. */
export type RenameSheetGroupRequest = Schemas['RenameSheetGroupRequest'];

/** Таблиця у структурі версії. */
export type TableDto = Schemas['TableDto'];

/**
 * Знахідка пошуку колонки за назвою чи кодом (директива "пошук колонки за
 * назвою замість голого ColumnDefId") — `GET /api/v1/column-defs/search`.
 */
export type ColumnDefSearchResultDto = Schemas['ColumnDefSearchResultDto'];

// ─────────────────────────────────────────────────────────────────────────────
// Створення сутностей.
//
// ⛔ Сім дій створення були недосяжні (`A7-42`), і сторож їх не бачив: він
// порівнював самі шляхи, тому `POST /templates` вважався покритим тим, що
// клієнт ЧИТАЄ `GET /templates`. Система не мала способу завести ані проєкт,
// ані шаблон, ані документ, ані користувача.
// ─────────────────────────────────────────────────────────────────────────────

/** Створення шаблону. */
export type CreateTemplateRequest = Schemas['CreateTemplateRequest'];

/** Створення версії шаблону; `cloneFromVersionId` дає клон замість порожньої. */
export type CreateTemplateVersionRequest = Schemas['CreateTemplateVersionRequest'];

/** Створення проєкту разом із календарем періодів. */
export type CreateProjectRequest = Schemas['CreateProjectRequest'];

/** Створення документа зі складом аркушів (`ФВ-3.2`). */
export type CreateDocumentRequest = Schemas['CreateDocumentRequest'];

/** Створення ролі з набором прав. */
export type CreateRoleRequest = Schemas['CreateRoleRequest'];

/** Створення користувача; локальний пароль — разовий (`ФВ-6.18`). */
export type CreateUserRequest = Schemas['CreateUserRequest'];

/** Запис довідника: створення або зміна. */
export type RegistryEntryUpsertDto = Schemas['RegistryEntryUpsertDto'];

/** Ідентифікатор створеного або зміненого запису довідника. */
export type RegistryEntryIdResponse = Schemas['RegistryEntryIdResponse'];

// ─────────────────────────────────────────────────────────────────────────────
// Тіла відповідей на створення.
//
// ⛔ Чотирнадцять дій сервера повертали АНОНІМНИЙ об'єкт, тому в схемі на
// їхньому місці лишалося порожнє тіло — і клієнту не було з чого зробити
// псевдонім. Обхідним шляхом стала форма на місці виклику
// (`apiFetch<{ projectId: number }>`), тобто рівно те, від чого захищає
// `D-137`: помилка в назві поля дає `undefined` там, де компілятор обіцяв
// число, і жоден тип цього не помітить (`A7-44`).
// ─────────────────────────────────────────────────────────────────────────────

/** Створений проєкт. */
export type ProjectIdResponse = Schemas['ProjectIdResponse'];

/** Створений шаблон. */
export type TemplateIdResponse = Schemas['TemplateIdResponse'];

/** Створена версія шаблону. */
export type VersionIdResponse = Schemas['VersionIdResponse'];

/** Створений документ. */
export type DocumentIdResponse = Schemas['DocumentIdResponse'];

/** Створена роль. */
export type RoleIdResponse = Schemas['RoleIdResponse'];

/** Створений користувач; ані пароля, ані хеша тут немає (`ФВ-6.11`). */
export type UserIdResponse = Schemas['UserIdResponse'];

/** Розпочатий сеанс симуляції разом із суб'єктом і прапорцем «лише читання». */
export type SimulationSessionResponse = Schemas['SimulationSessionResponse'];

/** Прийнята в чергу довга операція. */
export type JobAcceptedResponse = Schemas['JobAcceptedResponse'];

/** Зауваження до виразу: код, текст і позиція в тексті. */
export type DiagnosticInfo = Schemas['DiagnosticInfo'];

/** Результат перевірки виразу при введенні (`ФВ-9.15a`). */
export type ExpressionValidationDto = Schemas['ExpressionValidationDto'];

/** Склад мови виразів для діалекту й контексту. */
export type ExpressionMetadataDto = Schemas['ExpressionMetadataDto'];

/** Функція діалекту та її сигнатура. */
export type ExpressionFunctionDto = Schemas['ExpressionFunctionDto'];

/** Символ, на який може посилатися вираз: `CST.`, `!`, `@`, `HDR.`. */
export type ExpressionSymbolDto = Schemas['ExpressionSymbolDto'];

/** Тіло запиту на перевірку виразу. */
export type ValidateExpressionBody = Schemas['ValidateExpressionBody'];

/**
 * Діалект мови виразів (`D-113`).
 *
 * ⚠ Тип **згенерований** із серверного переліку, а не написаний тут. Коли до
 * нього додасться режим C# (`K-1`), тип розшириться сам, і TypeScript змусить
 * обробити новий випадок — замість того, щоб мовчки його не показати.
 */
export type ExpressionDialect = Schemas['ExpressionDialect'];

/**
 * Перегляд мапінгу на реальних рядках джерела (`ФВ-13.14`).
 *
 * ⛔ Тип несе не лише зв'язки, що зійшлися: `unmappedSourceFields` і
 * `uncoveredColumns` — це **розриви**, і саме заради них перегляд існує.
 */
export type MappingPreview = Schemas['MappingPreview'];

/** Підсумок одного мапінгу: що саме він поклав би в комірку. */
export type MappedFieldPreview = Schemas['MappedFieldPreview'];

/**
 * Заведення мапінгу поля джерела (Прогалина 1 директиви паритету зі старою
 * системою): куди лягає значення — колонка чи поле реєстру.
 */
export type FieldTargetKind = Schemas['FieldTargetKind'];

/** Спосіб згортання точок періоду в одне число (`D-118`). */
export type AggregationKind = Schemas['AggregationKind'];

/** Запит на створення мапінгу (`POST /api/v1/entity-field-maps`). */
export type CreateEntityFieldMapRequest = Schemas['CreateEntityFieldMapRequest'];

/** Мапінг у відповіді на створення. */
export type EntityFieldMapDto = Schemas['EntityFieldMapDto'];

/**
 * Що станеться з рядком джерела або з мапінгом.
 *
 * ⚠ Тип **згенерований** із серверного переліку: новий різновид розриву
 * змусить TypeScript обробити випадок, а не мовчки його не показати.
 */
export type MappingOutcome = Schemas['MappingOutcome'];

/** Область дії призначення ролі (ФВ-6.14, D-214): проєкти, за бажанням — аркуші й проміжок періодів. */
export type RoleScopeDto = Schemas['RoleScopeDto'];

/** Аркуш чинної версії шаблону проєкту — для області за аркушами (`GET /security/project-sheets`, D-214). */
export type GrantableSheet = Schemas['GrantableSheet'];

/** Особисте призначення ролі користувачу з межами й областю (`GET /users/{id}/role-assignments`). */
export type UserRoleAssignmentView = Schemas['UserRoleAssignmentView'];

/** Попередній перегляд зміни прав власної ролі ((v) 08.11, `POST /roles/{id}/permissions/preview`). */
export type RolePermissionsPreview = Schemas['RolePermissionsPreview'];

/** Носій ролі з підсумковим доступом до → після. */
export type RoleImpactUser = Schemas['RoleImpactUser'];

/** Розріз «ресурс → рівень → грант ролі» (ФВ-6.16, `GET /security/users/{id}/effective-access`). */
export type EffectiveAccessView = Schemas['EffectiveAccessView'];

/** Один внесок у підсумковий рівень доступу: роль, призначення, область, заборона. */
export type EffectiveAccessContribution = Schemas['EffectiveAccessContribution'];

export type TemplateHeaderGroupDto = Schemas['TemplateHeaderGroupDto'];

/** ✎ 25.11: попередній перегляд видалення проєкту з даними (`GET /api/v1/projects/{id}/deletion-preview`). */
export type ProjectPurgePreviewDto = Schemas['ProjectPurgePreviewDto'];
/** ✎ 25.11: тіло `POST /api/v1/projects/{id}/purge` — набраний код і причина. */
export type PurgeProjectRequest = Schemas['PurgeProjectRequest'];

/** ✎ 29.11: попередній перегляд архіву й видалення довідника (`GET /api/v1/registries/{code}/deletion-preview`). */
export type RegistryDeletionPreviewDto = Schemas['RegistryDeletionPreviewDto'];
/** ✎ 29.11: посилання, що не дає архівувати чи видалити довідник. */
export type RegistryDeletionBlocker = Schemas['RegistryDeletionBlocker'];
/** ✎ 29.11: тіло `POST /api/v1/registries/{code}/purge` — набраний код і причина. */
export type PurgeRegistryRequest = Schemas['PurgeRegistryRequest'];
/** ✎ 29.11: тіло `POST /api/v1/registries/{code}/archive` і `…/restore` — причина. */
export type RegistryArchiveRequest = Schemas['RegistryArchiveRequest'];
/** ✎ 29.11: архівований довідник (`GET /api/v1/registries/archived`). */
export type ArchivedRegistryDto = Schemas['ArchivedRegistryDto'];
/** ✎ 29.11: попередній перегляд видалення документа з даними (`GET /api/v1/documents/{id}/deletion-preview`). */
export type DocumentPurgePreviewDto = Schemas['DocumentPurgePreviewDto'];
/** ✎ 29.11: тіло `POST /api/v1/documents/{id}/purge` — набраний ключ документа і причина. */
export type PurgeDocumentRequest = Schemas['PurgeDocumentRequest'];
