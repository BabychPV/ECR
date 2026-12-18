import { apiFetch } from '@/api/client';
import type { CompactTableSliceDto, RowDto, TableSliceDto } from '@/api/types';

/**
 * ✎ perf-doc93: зріз таблиці для сітки — компактною формою (`GET …/tables/{id}/compact`), розгорнутою тут у той самий
 * `TableSliceDto`, що й `GET …/tables/{id}`. Решта клієнта (кеш `table-slice`, сітка, банер відновлення) формату не бачить.
 *
 * ⚠ Причина: HSE401 (6 430 рядків × 60 колонок) — 9,5 МБ JSON проти 4,4 МБ: код колонки в кожній комірці і
 * `"6.0000000000000000"` замість `"6"`. Розгортання повторює дані, крім хвостових нулів десяткових (те саме число).
 */
export function expandCompactSlice(compact: CompactTableSliceDto): TableSliceDto {
  const columns = compact.cellColumns;
  const rows = compact.rows.map((row): RowDto => {
    const cells: Record<string, unknown> = {};
    const pairs = row.c;
    for (let i = 0; i + 1 < pairs.length; i += 2) {
      const code = columns[Number(pairs[i])];
      if (code !== undefined) cells[code] = pairs[i + 1];
    }

    return {
      rowKey: row.k,
      ordinal: row.o ?? 0,
      rowKind: row.t,
      label: row.l ?? null,
      rowVersion: row.v,
      cells: cells as RowDto['cells'],
      isOrphaned: row.x ?? false,
      style: row.s ?? null,
      defaults: row.d ?? null,
    };
  });

  const { permissions, formats } = compact;
  if (permissions == null && formats == null) return { ...compact.slice, rows };

  return {
    ...compact.slice,
    rows,
    cellPermissions: ungroup(compact, permissions, compact.slice.cellPermissions),
    ...(formats == null ? {} : { cellFormats: ungroup(compact, formats, compact.slice.cellFormats ?? undefined) }),
  };
}

/** Група комірок компактної мапи: колонка `c` × значення `v` → індекси рядків `r`. */
interface CellGroups<T> {
  values: readonly T[];
  groups: readonly { c: number; v: number; r: readonly number[] }[];
}

/**
 * ✎ D3 (all1217): права й формати комірок сервер шле групами (`CompactTableSliceDto.Permissions/Formats`) — тут вони
 * стають тією самою мапою «рядок:колонка», що й у повному зрізі; ключі поза групами (`rest`) лишаються як були.
 * Лише форма передачі: `decide`/`userCellStyle` читають мапу, як і доти.
 */
function ungroup<T>(
  compact: CompactTableSliceDto,
  map: CellGroups<T> | null | undefined,
  rest: Readonly<Record<string, T>> | undefined,
): Record<string, T> {
  const out: Record<string, T> = { ...rest };
  if (map == null) return out;
  for (const group of map.groups) {
    const code = compact.cellColumns[group.c];
    const value = map.values[group.v];
    // ⛔ Не мовчати: загублена група відмов зробила б комірку на вигляд редаговною. Зламана відповідь — помилка запиту.
    if (code === undefined || value === undefined) throw new Error(`compact slice: group ${group.c}/${group.v} out of range`);
    for (const at of group.r) {
      const row = compact.rows[at];
      if (row === undefined) throw new Error(`compact slice: row ${at} out of range`);
      out[`${row.k}:${code}`] = value;
    }
  }

  return out;
}

/**
 * Зворотне до `expandCompactSlice` — та сама згортка, що на сервері (`CompactTableSliceDto.From`), без нормалізації
 * десяткових. Для стендів і тестів, що підставляють відповідь сервера.
 */
export function compactSlice(slice: TableSliceDto): CompactTableSliceDto {
  const cellColumns: string[] = [];
  const index = new Map<string, number>();
  const rows = slice.rows.map((row) => {
    const c: unknown[] = [];
    for (const [code, value] of Object.entries(row.cells)) {
      let at = index.get(code);
      if (at === undefined) {
        at = cellColumns.length;
        index.set(code, at);
        cellColumns.push(code);
      }

      c.push(at, value);
    }

    return {
      k: row.rowKey,
      v: row.rowVersion,
      c,
      t: row.rowKind,
      ...(row.ordinal === 0 ? {} : { o: row.ordinal }),
      ...(row.label == null ? {} : { l: row.label }),
      ...(row.isOrphaned === true ? { x: true } : {}),
      ...(row.style == null ? {} : { s: row.style }),
      ...(row.defaults == null ? {} : { d: row.defaults }),
    };
  });

  return { slice: { ...slice, rows: [] }, cellColumns, rows } as CompactTableSliceDto;
}

/** Чи відповідь — компактна форма (а не повний `TableSliceDto`, як віддають тестові заглушки старого маршруту). */
function isCompact(body: CompactTableSliceDto | TableSliceDto): body is CompactTableSliceDto {
  return 'cellColumns' in body && 'slice' in body;
}

/** Зріз таблиці документа для сітки (компактна форма, розгорнута в `TableSliceDto`). */
export async function fetchTableSlice(documentId: number, tableInstanceId: number): Promise<TableSliceDto> {
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact`,
  );

  return isCompact(body) ? expandCompactSlice(body) : body;
}

/** Рядків першого екрана (≈ два екрани сітки `70vh` у щільній темі): решта зрізу ще читається. */
export const HeadRows = 100;

/**
 * ✎ debts-1216-perf: чи перший екран (`rows` рядків) — уже весь зріз таблиці за станом таблиць документа (`GET …/tables/status`,
 * `rowCount` — більше з рядків бази й шаблону). Стану ще немає чи таблиця в ньому не одна (копії) — `false`: як доти.
 */
export function headCoversSlice(
  statuses: readonly { readonly tableDefId: number; readonly rowCount: number }[] | undefined,
  tableDefId: number,
  rows: number = HeadRows,
): boolean {
  if (!Array.isArray(statuses)) return false;
  const own = statuses.filter((status) => status.tableDefId === tableDefId);

  return own.length === 1 && own[0].rowCount <= rows;
}

/**
 * Перший екран (сторінка) зрізу: рядки в порядку сітки, скільки рядків у зрізі всього і ✎ perf-open (all1217) непрозорий
 * курсор наступної сторінки (`null`/немає — сторінка остання).
 */
export interface TableSliceHead {
  readonly slice: TableSliceDto;
  readonly totalRows: number;
  readonly nextCursor?: string | null;
}

/**
 * ✎ perf-doc93: перші `rows` рядків зрізу (`GET …/compact?rows=N`) — для показу, поки читається весь зріз. HSE401
 * (6 430 рядків): ~0,6 с проти ~2,7 с. ⛔ Лише для ПОКАЗУ: правки, підсумки, пошук, копіювання й вставка працюють зі
 * ЗРІЗОМ ЦІЛКОМ (кеш `table-slice`), не з цим.
 */
export async function fetchTableSliceHead(
  documentId: number,
  tableInstanceId: number,
  rows: number = HeadRows,
): Promise<TableSliceHead> {
  return fetchTableSlicePage(documentId, tableInstanceId, rows);
}

/**
 * ✎ perf-open (all1217): сторінка зрізу — без курсора перші `rows` рядків (`GET …/compact?rows=N`), з курсором — до `rows`
 * рядків ПІСЛЯ останнього виданого (`GET …/compact?cursor=…&limit=N`; конвенція API — курсор, не зсув), з тими самими
 * правами й мапами лише для них, скільки рядків у зрізі всього і курсор наступної сторінки. Курсор непрозорий: лише той,
 * що віддав сервер.
 */
export async function fetchTableSlicePage(
  documentId: number,
  tableInstanceId: number,
  rows: number,
  cursor?: string,
): Promise<TableSliceHead> {
  const query =
    cursor === undefined ? `rows=${String(rows)}` : `cursor=${encodeURIComponent(cursor)}&limit=${String(rows)}`;
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact?${query}`,
  );
  // Повна форма (тестові заглушки старого маршруту) — це весь зріз, як і в `fetchTableSlice`.
  if (!isCompact(body)) return { slice: body, totalRows: body.rows.length };
  const slice = expandCompactSlice(body);

  return { slice, totalRows: body.totalRows ?? slice.rows.length, nextCursor: body.nextCursor ?? null };
}

/**
 * ✎ perf-open (all1217): рядків на сторінку зрізу — межа сервера (`GetTableSliceHandler.MaxHeadRows`): кожна сторінка платить
 * свою частку незалежної від рядків роботи, тож сторінок — якомога менше.
 */
export const PageRows = 2000;

/**
 * ✎ perf-open (all1217): з якої кількості рядків таблиця читається СТОРІНКАМИ. Менша — решта зрізу ОДНИМ запитом: кожна
 * сторінка платить свою частку незалежної від рядків роботи (контекст зрізу, опис таблиці, мапи), і на копії live
 * HSE401 (6 430 рядків) сторінки по 1 600 давали ~+30 % процесорного часу сервера на відкриття проти одного запиту —
 * при 1000 користувачів це регрес. Сторінки лишаються для таблиць, де одна відповідь була б завеликою.
 */
export const PagedFromRows = 20_000;

/**
 * ✎ perf-open (all1217): зріз цілком — `first` (уже прочитаний перший екран чи перша сторінка) і решта. Таблиця менше
 * `PagedFromRows` рядків — решта ОДНИМ запитом; більша — сторінками по `PageRows` ПОСЛІДОВНО за курсором сервера
 * (`nextCursor`: непрозорий, наступну сторінку не вгадати), склеєними в той самий `TableSliceDto`, що й `fetchTableSlice`.
 * Сторінки не зійшлися (рядок додали/видалили між запитами, інший склад колонок) чи курсора немає — зріз цілком одним
 * запитом, як доти: результат завжди узгоджений.
 */
export async function fetchTableSliceRest(
  documentId: number,
  tableInstanceId: number,
  first: TableSliceHead,
): Promise<TableSliceDto> {
  if (first.totalRows <= first.slice.rows.length) return first.slice;
  if (first.totalRows < PagedFromRows || first.nextCursor == null) return fetchTableSlice(documentId, tableInstanceId);

  const pages: TableSliceHead[] = [first];
  let read = first.slice.rows.length;
  let cursor: string | null | undefined = first.nextCursor;
  // Межа кроків — від кількості рядків: курсор, що не закінчується, не крутить запити без кінця.
  const maxPages = Math.ceil(first.totalRows / PageRows) + 2;
  while (cursor != null && pages.length <= maxPages) {
    const page = await fetchTableSlicePage(documentId, tableInstanceId, PageRows, cursor);
    if (page.slice.rows.length === 0) break;
    pages.push(page);
    read += page.slice.rows.length;
    cursor = read < page.totalRows ? page.nextCursor : null;
  }

  return mergeSlicePages(pages) ?? fetchTableSlice(documentId, tableInstanceId);
}

/** Зріз цілком сторінками від початку (перечитування великої таблиці, коли першого екрана вже не треба). */
export async function fetchTableSlicePaged(documentId: number, tableInstanceId: number): Promise<TableSliceDto> {
  const first = await fetchTableSlicePage(documentId, tableInstanceId, PageRows);
  return fetchTableSliceRest(documentId, tableInstanceId, first);
}

type StyleAccess = NonNullable<TableSliceDto['styleAccess']>;

/**
 * ✎ perf-open (all1217): сторінки зрізу (у порядку зсуву) → той самий `TableSliceDto`, що й зріз цілком; `null`, якщо
 * сторінки не узгоджені (різна кількість рядків усього, рядок двічі чи не всі рядки, інший склад колонок).
 *
 * Покоміркові мапи (`"{rowKey}:{code}"`) — об'єднання; рядки й `outOfWindowCells` — підряд; опис таблиці — з першої.
 * `styleAccess` — зведення сторінки (рядок/колонка «заборонені цілком» лише В МЕЖАХ сторінки), тож воно склеюється за
 * значенням, а не полями: комірка заборонена ⇔ заборонена на своїй сторінці (`styleAllowed` у `userCellStyle.ts`).
 */
export function mergeSlicePages(pages: readonly TableSliceHead[]): TableSliceDto | null {
  const [head] = pages;
  if (head === undefined) return null;
  const total = head.totalRows;
  const columnIds = head.slice.columns.map((column) => column.id).join(',');
  const seen = new Set<string>();
  const rows: TableSliceDto['rows'] = [];

  for (const page of pages) {
    if (page.totalRows !== total) return null;
    if (page.slice.columns.map((column) => column.id).join(',') !== columnIds) return null;
    for (const row of page.slice.rows) {
      if (seen.has(row.rowKey)) return null;
      seen.add(row.rowKey);
      rows.push(row);
    }
  }
  if (rows.length !== total) return null;

  const slices = pages.map((page) => page.slice);
  const union = <V>(pick: (slice: TableSliceDto) => Readonly<Record<string, V>> | null | undefined) => {
    let any = false;
    const merged: Record<string, V> = {};
    for (const slice of slices) {
      const map = pick(slice);
      if (map == null) continue;
      any = true;
      Object.assign(merged, map);
    }
    return any ? merged : null;
  };

  const outOfWindow = slices.some((slice) => slice.outOfWindowCells != null)
    ? slices.flatMap((slice) => slice.outOfWindowCells ?? [])
    : head.slice.outOfWindowCells;
  const formulaOverride =
    head.slice.formulaOverride == null
      ? head.slice.formulaOverride
      : { ...head.slice.formulaOverride, manualCells: union((slice) => slice.formulaOverride?.manualCells) ?? {} };

  return {
    ...head.slice,
    rows,
    cellPermissions: union((slice) => slice.cellPermissions) ?? {},
    cellConfirmations: union((slice) => slice.cellConfirmations) ?? {},
    cellFormats: union((slice) => slice.cellFormats) ?? head.slice.cellFormats,
    cellStyles: union((slice) => slice.cellStyles) ?? head.slice.cellStyles,
    calcErrors: union((slice) => slice.calcErrors) ?? head.slice.calcErrors,
    dependentMonths: union((slice) => slice.dependentMonths) ?? head.slice.dependentMonths,
    outOfWindowCells: outOfWindow,
    formulaOverride,
    styleAccess: mergeStyleAccess(slices),
  } as TableSliceDto;
}

/** Зведення права фарбування сторінок → одне, з тим самим значенням «комірка заборонена» для кожної комірки. */
function mergeStyleAccess(slices: readonly TableSliceDto[]): StyleAccess | null | undefined {
  const [first] = slices;
  if (first === undefined) return null;
  if (slices.every((slice) => slice.styleAccess == null)) return first.styleAccess;

  const pageCodes = (slice: TableSliceDto) => slice.columns.map((column) => column.code);
  const allowedPages = slices.filter((slice) => slice.styleAccess?.canStyle === true);
  if (allowedPages.length === 0) {
    // Фарбувати не можна ніде: причина сторінки з найбільшою кількістю рядків (сервер бере найчастішу по комірках).
    const widest = slices.reduce((best, slice) => (slice.rows.length > best.rows.length ? slice : best), first);
    return widest.styleAccess ?? null;
  }

  const deniedRows = new Set<string>();
  const cells: Record<string, string> = {};
  // Колонка заборонена цілком у таблиці ⇔ у кожній сторінці (сторінка без права — заборонена вся).
  const everywhere = new Set(pageCodes(first));
  for (const slice of slices) {
    const access = slice.styleAccess;
    if (access == null) continue;
    if (!access.canStyle) {
      for (const row of slice.rows) deniedRows.add(row.rowKey);
      continue;
    }
    const pageColumns = new Set(access.styleDeniedColumnCodes);
    for (const code of [...everywhere]) if (!pageColumns.has(code)) everywhere.delete(code);
  }

  let truncated = false;
  for (const slice of slices) {
    const access = slice.styleAccess;
    if (access == null || !access.canStyle) continue;
    truncated ||= access.truncated;
    for (const key of access.styleDeniedRowKeys) deniedRows.add(key);
    Object.assign(cells, access.styleDeniedCells);
    // Колонка, заборонена лише на цій сторінці, — покомірково для рядків сторінки (решта сторінок її дозволяє).
    for (const code of access.styleDeniedColumnCodes) {
      if (everywhere.has(code)) continue;
      for (const row of slice.rows) {
        if (!access.styleDeniedRowKeys.includes(row.rowKey)) cells[`${row.rowKey}:${code}`] = 'PageColumnDenied';
      }
    }
  }

  return {
    canStyle: true,
    deniedReason: null,
    styleDeniedRowKeys: [...deniedRows],
    styleDeniedColumnCodes: [...everywhere],
    styleDeniedCells: cells,
    truncated,
  };
}
