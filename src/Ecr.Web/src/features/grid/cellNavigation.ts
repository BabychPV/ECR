import { useSyncExternalStore } from 'react';
import { registerCellNavigator } from './cellNavigationPort';

/**
 * Navigation from a validation finding to a grid cell (`FR-5.6`).
 *
 * ⛔ The findings panel (`ValidationPanel`) lives in the PAGE chunk, while the grids live in
 * the lazy `SheetTables` chunk (`D-132`: `RevoGrid` is 79 % of the route weight,
 * budget 250 KB gzip). There is no direct link between them and there cannot be: the grid
 * of the target table may not exist yet at click time — it is mounted on
 * scroll (`SheetTables.tsx`) or lies on another sheet. So the navigation
 * request lives in a module store, not in a prop: the page puts it here
 * (via `import()`, so this module does not land in its chunk), `SheetTables`
 * mounts and scrolls the table slot, and the grid itself, after waiting for the slice, puts
 * focus on the cell and highlights it.
 *
 * ⚠ There is ONE request — the last. A new click replaces the previous one, even if it
 * has not completed yet: the person wants to go where they just clicked, not into a queue.
 */

/** Where to go: the finding address as the server returns it (`ValidationFindingDto`). */
export interface CellNavigationTarget {
  readonly tableDefId: number;
  /**
   * The exact table instance, if known (a held grid edit, AN-28 P2-1);
   * without it - the first instance with `tableDefId` on the sheet.
   */
  readonly tableInstanceId?: number;
  /** `null` — a finding on the table: navigate to the table itself only. */
  readonly rowKey: string | null;
  /** `null` — a finding on a row: focus the first data column. */
  readonly columnCode: string | null;
  /**
   * ✎ fx-live-b70-meds AC-2: `true` — the page stays in place, only the grid scrolls to the cell ("Go to" from Issues:
   * `keepInUpperThird` shifted the whole page by 251 px, the document header went off screen). Without the flag — as before (rows banner).
   */
  readonly keepPage?: boolean;
}

/**
 * Navigation request with a sequence number.
 *
 * ⚠ The number is there so that a repeated click on the SAME finding also works:
 * the person scrolled away and wants to go back. Comparing by address would say
 * "already done" and do nothing.
 */
export interface CellNavigationRequest extends CellNavigationTarget {
  /** Paging: the known place of the row in the table's own order - its page need not be loaded. */
  readonly position?: number;
  readonly seq: number;
}

let current: CellNavigationRequest | null = null;
let sequence = 0;
const listeners = new Set<() => void>();

function notify(): void {
  for (const listener of listeners) listener();
}

/** Sets a navigation request; the previous, unfinished one is discarded. */
export function requestCellNavigation(target: CellNavigationTarget): void {
  sequence += 1;
  current = {
    tableDefId: target.tableDefId,
    ...(target.tableInstanceId === undefined ? {} : { tableInstanceId: target.tableInstanceId }),
    rowKey: target.rowKey,
    columnCode: target.columnCode,
    ...(target.keepPage === true ? { keepPage: true } : {}),
    seq: sequence,
  };
  notify();
}

/** Current request; `null` — nowhere to navigate. */
export function currentCellNavigation(): CellNavigationRequest | null {
  return current;
}

/**
 * Marks the request as done.
 *
 * ⚠ Only if it is STILL the same request: a grid that finished an old navigation
 * after a new click must not erase the new one.
 */
export function completeCellNavigation(seq: number): void {
  if (current === null || current.seq !== seq) return;

  current = null;
  notify();
}

/** Resets an unfinished request: the page has gone, and a later mount must not "jump". */
export function clearCellNavigation(): void {
  if (current === null) return;

  current = null;
  notify();
}

export function subscribeCellNavigation(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Current navigation request as React state. */
export function useCellNavigation(): CellNavigationRequest | null {
  return useSyncExternalStore(subscribeCellNavigation, currentCellNavigation, currentCellNavigation);
}

/**
 * ✎ Review M4 (4): "first slice row" — navigation to a COLUMN without a specific row (a link to a month of the yearly
 * document: the month column). A server row key cannot look like this (control character).
 */
export const FirstRowKey = '\u0000first-row';

/** Cell coordinates in the RENDERED grid columns (`x`) and rows (`y`). */
export interface GridCellCoordinate {
  readonly x: number;
  readonly y: number;
}

/**
 * Grid coordinates of an address; `null` — there is no such row in the slice.
 *
 * ⛔ `x` is the index of the RENDERED column, not `slice.columns`: when there are row
 * labels, the grid inserts the label column FIRST (`DocumentGrid.gridColumns`),
 * and without the shift focus would land on a column left of the finding address — the same
 * defect class that audit §10.1 closed for paste (`dataColumnIndexOf`).
 *
 * ⚠ An unknown column (renamed in a new template version, hidden) is not a
 * failure but a navigation to the row: the row is known, and showing it is more honest than
 * nothing.
 */
export function cellCoordinateOf(
  slice: {
    readonly rows: readonly { readonly rowKey: string }[];
    readonly columns: readonly { readonly code: string }[];
  },
  hasRowLabelColumn: boolean,
  rowKey: string,
  columnCode: string | null,
): GridCellCoordinate | null {
  const y = rowKey === FirstRowKey ? (slice.rows.length > 0 ? 0 : -1) : slice.rows.findIndex((row) => row.rowKey === rowKey);
  if (y < 0) return null;

  const column = columnCode === null ? -1 : slice.columns.findIndex((c) => c.code === columnCode);
  const shift = hasRowLabelColumn ? 1 : 0;

  return { x: Math.max(0, column) + shift, y };
}

/** How long the target cell highlight lasts. */
export const NavigationHighlightMs = 4000;

// ✎ b18 D-132: needsInputStore comes here through a port without a static import of this module.
registerCellNavigator(requestCellNavigation);
