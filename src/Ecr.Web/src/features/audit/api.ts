import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import type { CellChangePage } from '@/api/types';
import { todayDateOnly } from '@/shared/format';
import { fileNameOf } from '@/shared/download/fileName';

/*
 * ⛔ Адреса записана ПОВНІСТЮ і поруч із викликом `apiFetch`, а не збирається
 * з помічника. Сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі` шукає в
 * коді клієнта саме літерали `/api/v1/…` разом із функцією поруч; винесений у
 * помічник префікс зробив би дію «недосяжною з інтерфейсу» для сторожа.
 */

/**
 * Походження зміни — ті самі значення, що пише `aud.CellChange.Origin`.
 * ✎ D-442: `ApproverEdit` — правка погоджувача поточного кроку на поданому аркуші до погодження.
 * ✎ D-461: `FormulaOverride` — ручне значення замість формули (з причиною); `FormulaRestored` — ручне значення
 * прибрано, комірку знову рахує формула (серверні `CellChangeOrigins.FormulaOverride`/`FormulaRestored`).
 */
export const cellChangeOrigins = [
  'UserEdit',
  'ApproverEdit',
  'Import',
  'ImportOverwrite',
  'FormulaOverride',
  'FormulaRestored',
  // ✎ D-603: ручне значення замість PI (людина) і повернення до значення PI (система — число в комірці від PI).
  'SourceOverride',
  'SourceRestored',
  'Recalculation',
  // ✎ C-1 (D-475): подія помилки розрахунку й її усунення — значення не змінюють (системні, не людські).
  'CalcError',
  'CalcErrorResolved',
  'Migration',
] as const;

/**
 * Походження, за якими стоїть ЛЮДИНА: правка в сітці та імпорт книги Excel (і звичайний, і з
 * явним перезаписом). Те саме, що серверні `CellChangeOrigins.IsHuman` / `HumanOriginsSql`.
 *
 * ⛔ AN-115: перерахунок, інтеграція, міграція — система. Вони теж несуть `changedByUserId` (того,
 * хто їх запустив), але ім'я біля числа, яке порахувала формула, читалося б як «це ввів він».
 * А імпорт — навпаки: число з книги ввела й застосувала конкретна людина, і «система» ховала б її.
 */
export const humanCellChangeOrigins: readonly string[] = [
  'UserEdit',
  'ApproverEdit',
  'Import',
  'ImportOverwrite',
  // ✎ D-461: як і на сервері (`IsHuman`), обидва — людські: ручне значення ставить і прибирає людина з правом.
  'FormulaOverride',
  'FormulaRestored',
  // ✎ D-603: ручне значення замість PI — людина; `SourceRestored` навмисно НІ (як `CellChangeOrigins.IsHuman`).
  'SourceOverride',
];

/** Чи зробила зміну з цим походженням людина (`humanCellChangeOrigins`). */
export function isHumanOrigin(origin: string | null | undefined): boolean {
  return origin !== null && origin !== undefined && humanCellChangeOrigins.includes(origin);
}

/**
 * ✎ D-461: причина, з якою перенос версії шаблону повертає формулу замість ручного значення
 * (`FormulaOverrideMigration.Reason` на сервері — незмінна константа, як і «Excel import»).
 */
export const VersionMigrationReason = 'Version migration';

/**
 * Чи зробила зміну КОМІРКИ людина — за походженням і, для повернення формули, за причиною.
 *
 * ✎ D-461 (рішення людини 30.10): `FormulaRestored`, який записав ПЕРЕНОС ВЕРСІЇ (`reason = "Version migration"`), —
 * дія системи: автор показується як «Система», а того, хто запустив перенос, видно в підказці (рядок журналу
 * зберігає його `changedByUserId` — нічого не переписується). Сервер це походження вважає людським
 * (`CellChangeOrigins.IsHuman`): на ньому стоять правила «ручне не перезаписувати» й `HumanOriginsSql`, тож
 * розрізнення лише для ПОКАЗУ живе тут, а не зміною класу походження в журналі.
 */
export function isHumanCellChange(change: { readonly origin: string | null | undefined; readonly reason?: string | null | undefined }): boolean {
  if (change.origin === 'FormulaRestored' && change.reason === VersionMigrationReason) return false;

  return isHumanOrigin(change.origin);
}

/**
 * Скільки місяців зміни лежать у «гарячому» журналі (`aud.CellChange`); старші партиції нічна задача
 * переносить в архів аудиту (`arc.AuditCellChange`, `arc.usp_ArchiveAudit`).
 *
 * ⚠ Те саме число, що `PartitionCheckJob.AuditArchiveOlderThanMonths` на сервері (D-247, припущення
 * 24 міс.). Тут воно лише для підказки «Archive» — читання архіву від нього НЕ залежить: сервер віддає
 * і гаряче, і архівне за будь-яким вікном, а рядок архіву сам несе `fromArchive`.
 */
export const AuditHotMonths = 24;

/** Ширина вікна «Archive» — менша за серверну стелю в 92 доби: добовий зсув пояса її не перевищить. */
export const ArchiveWindowDays = 90;

/**
 * Вікно «останні 90 днів перед межею архіву» (НФ-8.9.6): `to` — день перед першим числом місяця
 * `AuditHotMonths` місяців тому; обидві дати — включно, у поясі браузера, як решта вікон журналу.
 */
export function archiveWindow(today: Date = new Date()): { readonly from: string; readonly to: string } {
  const boundary = new Date(today.getFullYear(), today.getMonth() - AuditHotMonths, 1);
  const to = new Date(boundary.getFullYear(), boundary.getMonth(), boundary.getDate() - 1);
  const from = new Date(to.getFullYear(), to.getMonth(), to.getDate() - (ArchiveWindowDays - 1));

  return { from: todayDateOnly(from), to: todayDateOnly(to) };
}

/** Календарна дата без години — рівно те, що віддає `<input type="date">`. */
const DateOnly = /^(\d{4})-(\d{2})-(\d{2})$/;

/**
 * КОНТРАКТ МЕЖІ ВІКНА. Обрано ОДИН варіант і записано тут.
 *
 * ⛔ **`From` і `To` — календарні дати, обидві ВКЛЮЧНО.** Названий у `To` день
 * належить вікну цілком. Саме так підписи «From / To» читає людина, і саме
 * тому напис не змінюється.
 *
 * ⛔ **Сервер лишається незмінним, і це не компроміс.** У сервера `from`/`to` —
 * не дати, а МИТТЄВОСТІ UTC (`ChangedAt >= @from AND ChangedAt < @to`,
 * `AuditReader`), і `to` виключне. Додати добу там (`to.AddDays(1)`) означало б
 * зіпсувати кожного, хто передає справжню миттєвість: сторінка історії однієї
 * комірки, CSV-експорт, наскрізні тести — усі вони надсилають `…T17:20:00Z`, і
 * «плюс доба» зсунула б їм вікно на добу вперед. До того ж сервер не знає
 * поясу того, хто дивиться, тож «кінець доби» на сервері не має значення.
 * Доба губилася РІВНО ТУТ — у місці, де календарна дата стає миттєвістю, а це
 * місце одне, і воно клієнтське.
 *
 * ⚠ **Пояс — браузерний, свідомо.** `ChangedAt` зберігається в UTC, а на екран
 * його друкує `Timestamp` → `Intl.DateTimeFormat` БЕЗ `timeZone`, тобто в
 * поясі браузера. Межа вікна мусить жити в тому самому поясі, у якому людина
 * читає рядки, — інакше екран ховав би рядок, надрукований час якого лежить
 * усередині набраних дат, і це був би той самий дефект, лише на годину.
 *
 * ⚠ **Чому НЕ пояс майданчика, як у `PeriodsPage`/`ArchiveJob`.** `Site time
 * zone` — властивість ПРОЄКТУ (`Project.TimeZoneId`); періоди й архівація
 * живуть усередині одного проєкту, тож у них це значення визначене. Журнал
 * аудиту наскрізний: запит без `documentId` іде по всіх проєктах, і єдиного
 * поясу майданчика для нього не існує. Третій спосіб не вигадано — узято той
 * самий принцип («межа в тому ж поясі, що й показане значення»), а він тут
 * дає пояс браузера.
 *
 * ⚠ Значення, яке НЕ є голою датою (готова миттєвість ISO), проходить як є:
 * його вже привели до миттєвості, і другий зсув зіпсував би його.
 */
function instant(value: string, plusDays: number): string {
  const parts = DateOnly.exec(value);

  if (parts === null) return value;

  // ⚠ `new Date(рік, місяць, день + 1)` сам переносить через кінець місяця й
  // року, і саме він дає ПІВНІЧ У ПОЯСІ БРАУЗЕРА. `new Date('2026-09-23')`
  // дало б північ UTC — рівно та тиха помилка на добу, яку виправляє цей код.
  const at = new Date(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3]) + plusDays);

  return Number.isNaN(at.getTime()) ? value : at.toISOString();
}

/** Початок вікна: північ названої дати в поясі браузера. */
function windowStart(value: string): string {
  return instant(value, 0);
}

/**
 * Кінець вікна: північ НАСТУПНОЇ доби в поясі браузера.
 *
 * ⛔ Плюс доба — це і є виправлення. Сервер порівнює `ChangedAt < @to`, тож
 * «`to` = північ названого дня» виключала ввесь названий день. Наслідок був
 * тихий і найгірший з можливих: вікно за замовчуванням закінчується СЬОГОДНІ,
 * дивляться журнал теж сьогодні («хто щойно це змінив») — і він відповідав
 * «змін не було», тобто неправдою.
 */
function windowEnd(value: string): string {
  return instant(value, 1);
}

/**
 * Порядок сторінок журналів аудиту — ТІЛЬКИ серверний (клієнтське сортування однієї сторінки було б хибним між
 * сторінками). Типовий — найновіші першими; курсор прив'язаний до порядку, тож зміна порядку скидає курсор.
 */
export type AuditSort = components['schemas']['AuditSort'];

/** Типовий порядок: сервер віддає його, коли `sort` не задано, тож у адресу він не потрапляє. */
export const DefaultAuditSort: AuditSort = 'ChangedAtDesc';

/** Додає `sort` у запит, якщо порядок не типовий (адреса лишається читабельною). */
function applySort(params: URLSearchParams, sort: AuditSort | null | undefined): void {
  if (sort !== null && sort !== undefined && sort !== DefaultAuditSort) params.set('sort', sort);
}

/** Фільтр журналу змін комірок. */
interface CellChangeFilter {
  /** Порядок сторінок; `undefined` — типовий (найновіші першими). */
  readonly sort?: AuditSort | null;
  /** Початок вікна (`YYYY-MM-DD` або ISO); **обов'язковий**. Дата — ВКЛЮЧНО. */
  readonly from: string;
  /** Кінець вікна; **обов'язковий**. Дата — ВКЛЮЧНО: названий день у вікні (див. `windowEnd`). */
  readonly to: string;
  readonly documentId?: number | null;
  readonly rowKey?: string | null;
  readonly columnDefId?: number | null;
  /** Автор зміни — `UserId`, не SID. */
  readonly author?: number | null;
  /** ✎ fx-admin-polish-2: автор за ключем (`key` з `GET /audit/authors`, `system`, `anonymous`) — так він іде в адресі екрана. */
  readonly authorKey?: string | null;
  readonly origin?: string | null;
  readonly lateOnly?: boolean;
  /** Звітний період змін (AN-98): відсів на сервері до сторінки; `null` — усі періоди. */
  readonly periodKey?: number | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/**
 * Фільтр адресує РІВНО ОДНУ комірку — документ, рядок і колонка разом.
 *
 * ⚠ Це не косметика: сервер на такий запит вимагає `Document.View` замість
 * `Security.ViewAudit` і дозволяє вікно в 13 місяців замість 92 днів (`D15-16`).
 * Клієнт мусить знати різницю, щоб не показувати «вікно завелике» там, де
 * сервер його прийме.
 */
export function isSingleCell(filter: CellChangeFilter): boolean {
  return (
    filter.documentId !== null &&
    filter.documentId !== undefined &&
    filter.rowKey !== null &&
    filter.rowKey !== undefined &&
    filter.rowKey.length > 0 &&
    filter.columnDefId !== null &&
    filter.columnDefId !== undefined
  );
}

/**
 * Рядок запиту журналу.
 *
 * ⛔ Через `URLSearchParams`, а не склеюванням: `rowKey` — довільний текст із
 * шаблону, і `&`, `#` чи пробіл у ньому інакше обірвали б адресу. Саме на
 * незакодованому `#` уже падав `smoke.ps1` (крок 17, CLAUDE.md).
 *
 * ⚠ Порожні значення НЕ потрапляють у запит зовсім. `?rowKey=` сервер трактує
 * як відсутній фільтр, але адреса з порожніми хвостами накопичує їх і стає
 * нечитабельною — а саме її людина надсилає колезі.
 */
export function cellChangesQuery(filter: CellChangeFilter): string {
  const params = new URLSearchParams();

  params.set('from', windowStart(filter.from));
  params.set('to', windowEnd(filter.to));
  params.set('limit', String(filter.limit ?? 100));

  if (filter.documentId !== null && filter.documentId !== undefined) {
    params.set('documentId', String(filter.documentId));
  }

  if (filter.rowKey !== null && filter.rowKey !== undefined && filter.rowKey.length > 0) {
    params.set('rowKey', filter.rowKey);
  }

  if (filter.columnDefId !== null && filter.columnDefId !== undefined) {
    params.set('columnDefId', String(filter.columnDefId));
  }

  if (filter.author !== null && filter.author !== undefined) {
    params.set('author', String(filter.author));
  }

  if (filter.authorKey !== null && filter.authorKey !== undefined && filter.authorKey.length > 0) {
    params.set('authorKey', filter.authorKey);
  }

  if (filter.origin !== null && filter.origin !== undefined && filter.origin.length > 0) {
    params.set('origin', filter.origin);
  }

  // ⚠ `lateOnly=false` не надсилається: булеве за замовчуванням і так `false`,
  // а параметр у адресі виглядав би як свідомо обраний фільтр.
  if (filter.lateOnly === true) {
    params.set('lateOnly', 'true');
  }

  if (filter.periodKey !== null && filter.periodKey !== undefined) {
    params.set('periodKey', String(filter.periodKey));
  }

  applySort(params, filter.sort);

  if (filter.cursor !== null && filter.cursor !== undefined && filter.cursor.length > 0) {
    params.set('cursor', filter.cursor);
  }

  return params.toString();
}

/**
 * ✎ AC-8: рядок запиту `GET /audit/cells/columns` — колонки документа, змінені у вікні (варіанти фільтра «Column»).
 * Вікно — ті самі межі доби в поясі браузера, що й у переліку (`windowStart`/`windowEnd`).
 */
export function cellChangeColumnsQuery(from: string, to: string, documentId: number): string {
  const params = new URLSearchParams();
  params.set('from', windowStart(from));
  params.set('to', windowEnd(to));
  params.set('documentId', String(documentId));
  return params.toString();
}

/**
 * Рядок запиту CSV-експорту журналу комірок: ті самі фільтри й порядок, що в переліку, БЕЗ `limit` і `cursor` —
 * експорт віддає всю видачу фільтра (до стелі сервера), а не сторінку.
 */
function cellsExportQuery(filter: CellChangeFilter): string {
  const params = new URLSearchParams(cellChangesQuery({ ...filter, cursor: null }));
  params.delete('limit');

  return params.toString();
}

/** Сторінка журналу структурних змін (`BE-16`). */
export type StructureChangePage = components['schemas']['PagedResultOfStructureChangeView'];

/** Фільтр журналу структурних змін; вікно **обов'язкове**, як у журналі комірок. */
interface StructureChangeFilter {
  /** Початок вікна; дата — ВКЛЮЧНО. */
  readonly from: string;
  /** Кінець вікна; дата — ВКЛЮЧНО, як у `CellChangeFilter`. */
  readonly to: string;
  readonly entityType?: string | null;
  /** Автор зміни — `UserId`, не SID. */
  readonly changedByUserId?: number | null;
  readonly sort?: AuditSort | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/** Рядок запиту журналу структурних змін — ті самі правила, що в `cellChangesQuery`. */
export function structureChangesQuery(filter: StructureChangeFilter): string {
  const params = new URLSearchParams();

  // ⛔ Та сама межа, що в `cellChangesQuery`, і того самого помічника. Дві
  // вкладки одного екрана ділять ОДНУ пару дат; полагодити лише одну означало
  // б, що одна вкладка каже правду, а друга поруч — ні.
  params.set('from', windowStart(filter.from));
  params.set('to', windowEnd(filter.to));
  params.set('limit', String(filter.limit ?? 100));

  if (filter.entityType !== null && filter.entityType !== undefined && filter.entityType.length > 0) {
    params.set('entityType', filter.entityType);
  }

  if (filter.changedByUserId !== null && filter.changedByUserId !== undefined) {
    params.set('changedByUserId', String(filter.changedByUserId));
  }

  applySort(params, filter.sort);

  if (filter.cursor !== null && filter.cursor !== undefined && filter.cursor.length > 0) {
    params.set('cursor', filter.cursor);
  }

  return params.toString();
}

/**
 * Рядок запиту CSV-експорту: ті самі фільтри, що в переліку, але БЕЗ `limit` і
 * `cursor` — експорт віддає всю видачу фільтра, а не сторінку.
 */
function structureExportQuery(filter: StructureChangeFilter): string {
  const params = new URLSearchParams(structureChangesQuery({ ...filter, cursor: null }));
  params.delete('limit');

  return params.toString();
}

/** Завантажений CSV: тіло й ім'я, яке запропонував сервер (або `null`). */
interface StructureExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * CSV журналу структурних змін (`BE-16`).
 *
 * ⛔ `fetch` → blob, а не посилання: за посиланням браузер показав би відмову
 * (`422`, `403`) сирим JSON на порожній сторінці. Тут вона стає `EcrApiError`
 * і показується `ErrorAlert`-ом із текстом сервера.
 *
 * ⚠ `method: 'GET'` названо явно: сторож `EndpointCoverageTests` виводить
 * метод із назви функції, а `apiFetchResponse` у його переліку немає.
 */
export async function fetchStructureExport(filter: StructureChangeFilter): Promise<StructureExportFile> {
  const query = structureExportQuery(filter);
  const response = await apiFetchResponse(`/api/v1/audit/structure/export.csv?${query}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** CSV журналу змін комірок (гаряче + архів); ті самі `fetch` → blob і розбір відмов, що в `fetchStructureExport`. */
export async function fetchCellsExport(filter: CellChangeFilter): Promise<StructureExportFile> {
  const query = cellsExportQuery(filter);
  const response = await apiFetchResponse(`/api/v1/audit/cells/export.csv?${query}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** CSV журналу подій безпеки. */
export async function fetchSecurityExport(filter: SecurityEventFilter): Promise<StructureExportFile> {
  const params = new URLSearchParams(securityEventsQuery({ ...filter, cursor: null }));
  params.delete('limit');
  const response = await apiFetchResponse(`/api/v1/audit/security/export.csv?${params.toString()}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** Сторінка журналу подій погодження (`wf.ApprovalEvent`): подання, затвердження, відхилення, повернення. */
export type WorkflowEventPage = components['schemas']['PagedResultOfWorkflowEventView'];

/** Фільтр журналу подій погодження; вікно **обов'язкове**. */
interface WorkflowEventFilter {
  readonly from: string;
  readonly to: string;
  /** `Submit` | `Approve` | `ApproveStep` | `Reject` | `Reopen` | `Recall`. */
  readonly action?: string | null;
  /** Автор дії — `UserId`. */
  readonly changedByUserId?: number | null;
  readonly documentId?: number | null;
  readonly sort?: AuditSort | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/** Рядок запиту журналу подій погодження: вікно/курсор/порядок — як у решти журналів. */
export function workflowEventsQuery(filter: WorkflowEventFilter): string {
  const params = new URLSearchParams();
  params.set('from', windowStart(filter.from));
  params.set('to', windowEnd(filter.to));
  params.set('limit', String(filter.limit ?? 100));

  if (filter.action !== null && filter.action !== undefined && filter.action.length > 0) {
    params.set('action', filter.action);
  }

  if (filter.changedByUserId !== null && filter.changedByUserId !== undefined) {
    params.set('changedByUserId', String(filter.changedByUserId));
  }

  if (filter.documentId !== null && filter.documentId !== undefined) {
    params.set('documentId', String(filter.documentId));
  }

  applySort(params, filter.sort);

  if (filter.cursor !== null && filter.cursor !== undefined && filter.cursor.length > 0) {
    params.set('cursor', filter.cursor);
  }

  return params.toString();
}

/** CSV журналу подій погодження. */
export async function fetchWorkflowExport(filter: WorkflowEventFilter): Promise<StructureExportFile> {
  const params = new URLSearchParams(workflowEventsQuery({ ...filter, cursor: null }));
  params.delete('limit');
  const response = await apiFetchResponse(`/api/v1/audit/workflow/export.csv?${params.toString()}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** Сторінка журналу подій безпеки (`aud.SecurityEvent`, ФВ-5.24). */
export type SecurityEventPage = components['schemas']['PagedResultOfSecurityEventView'];

/** Фільтр журналу подій безпеки; вікно **обов'язкове**, як у решти журналів. */
interface SecurityEventFilter {
  readonly from: string;
  readonly to: string;
  readonly sort?: AuditSort | null;
  /** Тип події (`AccessDenied`, …). */
  readonly eventType?: string | null;
  /** Хто спричинив подію — `UserId`, не SID. */
  readonly changedByUserId?: number | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/** Рядок запиту журналу подій безпеки: вікно й курсор — як у журналі структури, тип події замість `entityType`. */
export function securityEventsQuery(filter: SecurityEventFilter): string {
  const params = new URLSearchParams(
    structureChangesQuery({
      from: filter.from,
      to: filter.to,
      changedByUserId: filter.changedByUserId ?? null,
      sort: filter.sort ?? null,
      limit: filter.limit ?? 100,
      cursor: filter.cursor ?? null,
    }),
  );

  if (filter.eventType !== null && filter.eventType !== undefined && filter.eventType.length > 0) {
    params.set('eventType', filter.eventType);
  }

  return params.toString();
}

/** Рядок запиту типів подій безпеки за вікном — та сама межа вікна, що в переліку (`windowStart`/`windowEnd`). */
export function securityEventTypesQuery(from: string, to: string): string {
  const params = new URLSearchParams();
  params.set('from', windowStart(from));
  params.set('to', windowEnd(to));

  return params.toString();
}

/**
 * ✎ P-1124-4: типи подій безпеки, що є у вікні, — варіанти фільтра «Event type». Поле було вільним текстом із
 * ТОЧНИМ збігом коду на сервері (`EventType = @eventType`): набране «Access denied» чи «access» давало порожній
 * журнал, а коду `AccessDenied` людина не знає.
 */
export function useSecurityEventTypes(from: string, to: string): UseQueryResult<string[]> {
  const query = securityEventTypesQuery(from, to);

  return useQuery({
    queryKey: ['audit-security-event-types', query],
    queryFn: () => apiFetch<string[]>(`/api/v1/audit/security/event-types?${query}`),
    staleTime: 60 * 1000,
  });
}

/** ✎ P-1124-4: типи сутностей журналу структурних змін у вікні — варіанти фільтра «Entity type» (те саме, що вище). */
export function useStructureEntityTypes(from: string, to: string): UseQueryResult<string[]> {
  const query = securityEventTypesQuery(from, to);

  return useQuery({
    queryKey: ['audit-structure-entity-types', query],
    queryFn: () => apiFetch<string[]>(`/api/v1/audit/structure/entity-types?${query}`),
    staleTime: 60 * 1000,
  });
}

// ✎ W-3: журнали безпеки, структури й погодження читаються сторінками — `journalPages.ts`.

/**
 * Сторінка журналу змін комірок.
 *
 * ⛔ Вікно `from`/`to` — обов'язкове, і хук не вміє його не передати:
 * `aud.CellChange` партиційована за `ChangedAt`, і запит без меж пішов би по
 * ВСІХ партиціях, включно з архівними. Це не оптимізація — це різниця між
 * «повільно» і «сервер зайнятий».
 *
 * ⚠ Той самий хук обслуговує і вкладку History інспектора комірки: історія
 * однієї комірки — це фільтр `documentId + rowKey + columnDefId`, а не окремий
 * маршрут (див. `isSingleCell`).
 */
export function useCellChanges(
  filter: CellChangeFilter,
  enabled = true,
): UseQueryResult<CellChangePage> {
  const query = cellChangesQuery(filter);

  return useQuery({
    enabled,
    queryKey: ['audit-cells', query],
    queryFn: () => apiFetch<CellChangePage>(`/api/v1/audit/cells?${query}`),
  });
}
