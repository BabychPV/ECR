import type { TableSliceDto } from '@/api/types';
import { fetchTableSlice, fetchTableSlicePage, PageRows, type TableSliceHead } from './sliceFetch';

/**
 * ✎ perf-open (all1217): решта зрізу великої таблиці (від `PagedFromRows` рядків) — сторінками по `PageRows` ПОСЛІДОВНО
 * за курсором сервера (`nextCursor`), склеєними в той самий `TableSliceDto`, що й `fetchTableSlice`; не зійшлися — зріз
 * цілком одним запитом. ✎ bundle (all1217): окремий модуль — його вантажить `fetchTableSliceRest` через `import()`.
 */
export async function readRestPages(
  documentId: number,
  tableInstanceId: number,
  first: TableSliceHead,
): Promise<TableSliceDto> {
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
