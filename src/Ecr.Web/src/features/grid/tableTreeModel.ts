import type { DocumentTableDto } from '@/api/types';
import type { TableStatus } from '@/features/documents/api';
import { parseChatKey } from '@/features/tableChat/chatKey';

/**
 * Модель дерева таблиць аркуша (`UI-22`): стан кожної таблиці, фільтр, ключ в адресі.
 *
 * ⚠ Чисті функції без React: дерево (`TableNavigator`) і робоче місце (`SheetWorkspace`)
 * лише малюють те, що тут пораховано, а правила стану перевіряються без DOM.
 */

/**
 * Стан таблиці в дереві — рівно ті крапки, що в макеті (`docs/design/hybrid/index.html`,
 * `.dot.empty|partial|filled|error`), плюс `none`.
 *
 * ⚠ `none` — людині в цій таблиці заповнювати нічого (`inputCells === 0`: усе формульне,
 * закрите правилом періоду або динамічна без рядків). Це правило `R-13` із `summarize`:
 * така таблиця не «заповнена» і не «порожня».
 *
 * ⛔ `unknown` — статусу ще немає (запит летить або відмовив). Сірий «порожній» тут збрехав
 * би так само, як зелений стан неперевіреного документа (`A7-28`).
 */
export type TableFillState = 'unknown' | 'none' | 'empty' | 'partial' | 'filled' | 'error';

/** Рядок дерева: таблиця аркуша з її станом. */
export interface TableTreeItem {
  readonly table: DocumentTableDto;
  readonly state: TableFillState;
  /** Помилки перевірки; `null` — документ не перевіряли. */
  readonly errors: number | null;
  /** Попередження перевірки; `null` — документ не перевіряли. */
  readonly warnings: number | null;
  readonly filledCells: number | null;
  readonly inputCells: number | null;
}

/**
 * Зводить таблиці аркуша зі статусами (`GET …/tables/status`).
 *
 * ⚠ Статус адресований ОПИСОМ таблиці (`tableDefId`), а не екземпляром — так само, як
 * зауваження (`SheetTables`, перехід до комірки). Порядок — `tableOrdinal`, як у шаблоні:
 * груп у `DocumentTableDto` немає, тому дерево пласке (D15-06, картка UI-22).
 */
export function buildTableTree(
  tables: readonly DocumentTableDto[],
  statuses: readonly TableStatus[] | undefined,
): TableTreeItem[] {
  // ⛔ Ключ — аркуш І опис таблиці. Статус чужого аркуша (зокрема прихованого від цієї ролі)
  // не потрапляє в дерево, навіть якщо прийшов у відповіді: дерево знає лише таблиці, які
  // сервер віддав у `GET …/tables` для активного аркуша (вимога «прихований аркуш», P1).
  const byDef = new Map<string, TableStatus>();
  for (const status of statuses ?? []) byDef.set(statusKey(status.sheetCode, status.tableDefId), status);

  return [...tables]
    .sort((a, b) => a.tableOrdinal - b.tableOrdinal)
    .map((table) => {
      const status = statuses === undefined ? undefined : byDef.get(statusKey(table.sheetCode, table.tableDefId));

      return {
        table,
        state: fillStateOf(status),
        errors: status?.errorCount ?? null,
        warnings: status?.warningCount ?? null,
        filledCells: status?.filledCells ?? null,
        inputCells: status?.inputCells ?? null,
      };
    });
}

function statusKey(sheetCode: string, tableDefId: number): string {
  return `${sheetCode}\u0000${String(tableDefId)}`;
}

/** Стан однієї таблиці за її статусом. */
export function fillStateOf(status: TableStatus | undefined): TableFillState {
  if (status === undefined) return 'unknown';

  // ⚠ Помилка важить більше за заповненість: заповнена таблиця з помилкою — не готова.
  if (status.errorCount !== null && status.errorCount > 0) return 'error';
  if (status.inputCells <= 0) return 'none';
  if (status.filledCells <= 0) return 'empty';
  if (status.filledCells >= status.inputCells) return 'filled';

  return 'partial';
}

/** Фільтр дерева: текст і «лише з помилками» (макет: `Filter tables` + кнопка-трикутник). */
export interface TableTreeFilter {
  readonly query: string;
  readonly errorsOnly: boolean;
}

/**
 * Відбирає рядки дерева за фільтром.
 *
 * ⚠ Текст шукається в назві (мовою інтерфейсу), коді й номері таблиці без урахування
 * регістру: людина пам'ятає таблицю або назвою, або номером із паперової форми.
 */
export function filterTableTree(
  items: readonly TableTreeItem[],
  filter: TableTreeFilter,
  nameOf: (table: DocumentTableDto) => string,
  issueCounts?: ReadonlyMap<string, number>,
): TableTreeItem[] {
  const query = filter.query.trim().toLocaleLowerCase();
  const all = items.map((item) => item.table);

  return items.filter((item) => {
    // Позначка в дереві - помилка перевірки АБО проблема розрахунку (issueCounts, AN-69): фільтр ⚠ бачить обидві.
    if (filter.errorsOnly && item.state !== 'error' && (issueCounts?.get(item.table.tableCode) ?? 0) <= 0) return false;
    if (query.length === 0) return true;

    const haystack = `${String(tableNumber(item.table, all))} ${item.table.tableCode} ${nameOf(item.table)}`;
    return haystack.toLocaleLowerCase().includes(query);
  });
}

/**
 * Скільки таблиць аркуша заповнено повністю — за тим самим правилом, що `summarize` (`R-13`).
 *
 * ⚠ Лише по рядках ДЕРЕВА, тобто по таблицях активного аркуша з відповіді сервера, — не по всіх
 * аркушах документа. Помилки/попередження — `null`, якщо жодна таблиця аркуша не має числа
 * (не перевіряли або роль не бачить лічильників): «невідомо» — не «0».
 */
export function sheetProgress(items: readonly TableTreeItem[]): {
  readonly filled: number;
  readonly total: number;
  readonly errors: number | null;
  readonly warnings: number | null;
} {
  let filled = 0;
  let total = 0;
  let errors: number | null = null;
  let warnings: number | null = null;

  for (const item of items) {
    if (item.inputCells !== null && item.inputCells > 0) {
      total += 1;
      if (item.filledCells !== null && item.filledCells >= item.inputCells) filled += 1;
    }

    if (item.errors !== null) errors = (errors ?? 0) + item.errors;
    if (item.warnings !== null) warnings = (warnings ?? 0) + item.warnings;
  }

  return { filled, total, errors, warnings };
}

/** Число лічильника для показу: `null` (невідомо) — «—», ніколи не «0». */
export function countText(count: number | null): string {
  return count === null ? '—' : String(count);
}

/**
 * Ключ таблиці в адресі (`?table=`).
 *
 * ⚠ Код таблиці, а не `tableInstanceId`: екземпляр свій на кожен період (`R-A6`), і
 * посилання «той самий документ, та сама таблиця, інший місяць» з ідентифікатором
 * екземпляра вело б у нікуди. Якщо ж код на аркуші не унікальний (кілька екземплярів
 * одного опису), — `#<tableInstanceId>`, щоб другий екземпляр не був недосяжним.
 */
export function tableUrlKey(table: DocumentTableDto, tables: readonly DocumentTableDto[]): string {
  const sameCode = tables.filter((other) => other.tableCode === table.tableCode).length;

  return sameCode > 1 ? `#${String(table.tableInstanceId)}` : table.tableCode;
}

/**
 * ✎ integ-sheet-open-table AC-2: з чого обрати таблицю, коли адреса її не називає.
 */
export interface TableChoiceHints {
  /** Остання таблиця, яку людина дивилась на цьому аркуші (ключ адреси, `tableUrlKey`); `null` — немає. */
  readonly remembered?: string | null;
  /** Проблеми розрахунку, які бачить людина, за кодом таблиці (`countByTable`). */
  readonly issueCounts?: ReadonlyMap<string, number>;
  /** Заповненість і помилки таблиць (`GET …/tables/status`); немає — ще не відомо. */
  readonly statuses?: readonly TableStatus[] | undefined;
}

/** Таблиця за ключем адреси (`?table=`, «Go to», посилання з чату TC02); немає такої на аркуші — `undefined`. */
export function findByKey(key: string | null | undefined, ordered: readonly DocumentTableDto[]): DocumentTableDto | undefined {
  if (key === null || key === undefined || key.length === 0) return undefined;
  // TC02: `КОД#sheetCopyId` names the table of that COPY of the sheet (a mention link); a bare code - any sheet.
  const parsed = parseChatKey(key);

  return key.startsWith('#')
    ? ordered.find((table) => String(table.tableInstanceId) === key.slice(1))
    : ordered.find(
        (table) =>
          table.tableCode === parsed.tableCode && (parsed.sheetCode === null || table.sheetCode === parsed.sheetCode)
          && (parsed.sheetCopyId === null || (table.sheetCopyId ?? null) === parsed.sheetCopyId),
      );
}

/**
 * Таблиця аркуша для показу.
 *
 * ✎ integ-sheet-open-table (людина 29.11, doc 96 Dust: аркуш відкривався на порожній 6.01, а рядки з проблемами — у 6.12,
 * видно лише через Issues → Go to): без адреси бралась перша за порядком шаблону. Тепер порядок (AC-2):
 * явна адреса > остання переглянута таблиця цього аркуша > перша з проблемами (розрахунку чи перевірки) > перша з даними >
 * перша за порядком шаблону. Застаріла адреса чи пам'ять (таблиці на аркуші немає) — наступний крок.
 */
export function resolveTable(
  key: string | null,
  tables: readonly DocumentTableDto[],
  hints: TableChoiceHints = {},
): DocumentTableDto | undefined {
  const ordered = [...tables].sort((a, b) => a.tableOrdinal - b.tableOrdinal);

  const explicit = findByKey(key, ordered) ?? findByKey(hints.remembered, ordered);
  if (explicit !== undefined) return explicit;

  const byDef = new Map<string, TableStatus>();
  for (const status of hints.statuses ?? []) byDef.set(statusKey(status.sheetCode, status.tableDefId), status);
  const statusOf = (table: DocumentTableDto): TableStatus | undefined => byDef.get(statusKey(table.sheetCode, table.tableDefId));

  const withProblems = ordered.find(
    (table) => (hints.issueCounts?.get(table.tableCode) ?? 0) > 0 || (statusOf(table)?.errorCount ?? 0) > 0,
  );
  if (withProblems !== undefined) return withProblems;

  return ordered.find((table) => (statusOf(table)?.filledCells ?? 0) > 0) ?? ordered[0];
}

/** Ключ пам'яті «остання переглянута таблиця аркуша»: документ, аркуш і копія аркуша. */
export function lastTableStorageKey(documentId: number, table: Pick<DocumentTableDto, 'sheetCode' | 'sheetCopyId'>): string {
  return `ecr.sheet.lastTable:${String(documentId)}:${table.sheetCode}:${String(table.sheetCopyId ?? '')}`;
}

/**
 * Номер таблиці для людини: 1, 2, 3… у порядку шаблону на аркуші.
 *
 * ⚠ Не `tableOrdinal`: сервер нумерує порядок з нуля (`TableDefHandlers`, нова таблиця —
 * `Max + 1` від 0) і допускає пропуски після перестановок, тож сирий порядок давав «0 Facility
 * details». Макет (`screen-document.js`, `tb.no`) рахує з одиниці; груп у `DocumentTableDto`
 * немає (D15-06), тому номер плаский, без «1.1».
 *
 * ⛔ Позиція — серед УСІХ таблиць аркуша, а не відфільтрованих деревом: інакше номер таблиці
 * змінювався б від пошуку.
 */
export function tableNumber(table: DocumentTableDto, tables: readonly DocumentTableDto[]): number {
  const ordered = [...tables].sort((a, b) => a.tableOrdinal - b.tableOrdinal);
  const index = ordered.findIndex((candidate) => candidate.tableInstanceId === table.tableInstanceId);

  return index < 0 ? ordered.length + 1 : index + 1;
}
