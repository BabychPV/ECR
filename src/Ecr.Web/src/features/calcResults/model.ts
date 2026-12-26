import type {
  CalculationYearColumn,
  CalculationYearEquipment,
  CalculationYearMethodology,
  CalculationYearMonth,
  CalculationYearRows,
  CalculationYearSubstance,
  CalculationYearTable,
  CalculationYearUnit,
} from './api';
import { monthParams } from '@/shared/documentMonth';

/**
 * Model of the "Calculation results" screen (CALC-RESULTS.md): a flat row list for the virtualized grid — bands
 * "sheet → table → equipment · methodology", output rows and the table's "more" row when not all its pages are loaded.
 * No React and no i18n: tested with pure functions.
 *
 * ⚠ Tables come from the summary (counters), their rows — as pages, only for expanded tables; filters are applied by
 * the server (one rule for the summary, pages and export).
 */

/** An output with resolved references to the lookups of ITS OWN page. */
export interface ResultRow {
  readonly id: string;
  readonly table: CalculationYearTable;
  readonly equipment: CalculationYearEquipment;
  readonly methodology: CalculationYearMethodology | null;
  readonly substance: CalculationYearSubstance | null;
  readonly unit: CalculationYearUnit | null;
  readonly column: CalculationYearColumn | null;
  readonly outputCode: string;
  readonly values: readonly unknown[];
  readonly states: string;
  readonly yearTotal: unknown;
  readonly monthsIncluded: number;
}

/** A flat list row. */
export type GridItem =
  | { readonly kind: 'sheet'; readonly key: string; readonly table: CalculationYearTable }
  | { readonly kind: 'table'; readonly key: string; readonly table: CalculationYearTable }
  | { readonly kind: 'group'; readonly key: string; readonly row: ResultRow }
  | { readonly kind: 'output'; readonly key: string; readonly row: ResultRow }
  | { readonly kind: 'more'; readonly key: string; readonly table: CalculationYearTable; readonly loaded: number; readonly total: number };

/**
 * fx-common-column-added-mid-year: months (1…12) that were approved before the column of the output was added. They have no number, and the
 * year total does without them.
 */
export function monthsWithoutColumn(row: Pick<ResultRow, 'states'>): number[] {
  return Array.from(row.states).flatMap((state, i) => (state === 'l' ? [i + 1] : []));
}

function at<T>(list: readonly T[], index: number | null | undefined): T | null {
  return index === null || index === undefined ? null : (list[index] ?? null);
}

/** Page rows with resolved indexes. */
export function resolvePage(table: CalculationYearTable, page: CalculationYearRows): ResultRow[] {
  return page.rows.flatMap((row) => {
    const equipment = page.equipment[row.equipment];
    if (equipment === undefined) return [];
    return [
      {
        id: row.id,
        table,
        equipment,
        methodology: at(page.methodologies, row.methodology),
        substance: at(page.substances, row.substance),
        unit: at(page.units, row.unit),
        column: at(page.columns, row.column),
        outputCode: row.outputCode,
        values: row.values,
        states: row.states,
        yearTotal: row.yearTotal,
        monthsIncluded: row.monthsIncluded,
      },
    ];
  });
}

/**
 * Table page cursors consecutively from the start: the first is `null`, each next is the previous `nextCursor`. Page
 * `i` is requested only when page `i − 1` has been read and is not the last (only the server knows the cursor; there is no offset —
 * it would skip rows on a changing set). `want` — how many pages the screen wants, `loaded(i)` — the page that has been read.
 */
export function pageCursors(
  want: number,
  loaded: (index: number) => Pick<CalculationYearRows, 'nextCursor'> | undefined,
): (string | null)[] {
  const cursors: (string | null)[] = [];
  let cursor: string | null = null;
  for (let i = 0; i < want; i++) {
    cursors.push(cursor);
    const next = loaded(i)?.nextCursor;
    if (next === undefined || next === null) break;
    cursor = next;
  }
  return cursors;
}

/** Sheet band key. */
export function sheetKey(table: CalculationYearTable): string {
  return `s${String(table.sheetDefId)}~${String(table.sheetCopyId ?? '')}`;
}

/** Key of the "equipment · methodology" band (within a table). */
export function groupKey(row: ResultRow): string {
  return `${row.table.key}/e${row.equipment.rowKey ?? ''}:${row.methodology === null ? 'f' : String(row.methodology.methodologyId)}`;
}

/** What is already loaded for a table: rows consecutively from the start and how many there are in total (with filters). */
export interface LoadedTable {
  readonly rows: readonly ResultRow[];
  readonly total: number;
}

/**
 * Flat list: sheet → table (collapsed until expanded) → equipment · methodology → outputs → "more".
 * `collapsed` — collapsed sheets and equipment groups; `open` — expanded tables (only their rows are read).
 */
export function gridItems(
  tables: readonly CalculationYearTable[],
  loaded: ReadonlyMap<string, LoadedTable>,
  collapsed: ReadonlySet<string>,
  open: ReadonlySet<string>,
): GridItem[] {
  const items: GridItem[] = [];
  let lastSheet = '';
  for (const table of tables) {
    const sheet = sheetKey(table);
    if (sheet !== lastSheet) {
      items.push({ kind: 'sheet', key: sheet, table });
      lastSheet = sheet;
    }
    if (collapsed.has(sheet)) continue;
    items.push({ kind: 'table', key: table.key, table });
    if (!open.has(table.key)) continue;

    const data = loaded.get(table.key);
    let lastGroup = '';
    for (const row of data?.rows ?? []) {
      const group = groupKey(row);
      if (group !== lastGroup) {
        items.push({ kind: 'group', key: group, row });
        lastGroup = group;
      }
      if (collapsed.has(group)) continue;
      items.push({ kind: 'output', key: row.id, row });
    }
    const count = data?.rows.length ?? 0;
    const total = data?.total ?? table.matched;
    if (data === undefined || count < total) {
      items.push({ kind: 'more', key: `${table.key}/more`, table, loaded: count, total });
    }
  }
  return items;
}

/** Month counters for the footer. */
export function runCounts(months: readonly CalculationYearMonth[]): { current: number; outOfDate: number; none: number } {
  const states = months.map((m) => m.runState);
  return {
    current: states.filter((s) => s === 'current').length,
    outOfDate: states.filter((s) => s === 'outOfDate').length,
    none: states.filter((s) => s === 'noRun' || s === 'notOpened').length,
  };
}

/** Default for the annual layout's "result month": the latest with a run, otherwise January. */
export function latestRunMonth(months: readonly CalculationYearMonth[]): number {
  let found = 1;
  for (const month of months) {
    if (month.runState === 'current' || month.runState === 'outOfDate') found = month.month;
  }
  return found;
}

/**
 * URL of the document at the output's sheet/table/month (the "Open source cell" button and the month header). Parameters —
 * those read by `DocumentPage` (`periodKey`, `sheet` = sheet code or `code~copy`, `table` = table code).
 */
export function documentHref(documentId: number, periodKey: number, row?: ResultRow | undefined): string {
  const params = new URLSearchParams(monthParams(periodKey));
  const table = row?.table;
  if (table !== undefined && table.tableDefId !== 0) {
    const copy = table.sheetCopyId;
    params.set('sheet', copy === null || copy === undefined ? table.sheetCode : `${table.sheetCode}~${String(copy)}`);
    params.set('table', table.tableCode);
  }
  return `/documents/${String(documentId)}?${params.toString()}`;
}
