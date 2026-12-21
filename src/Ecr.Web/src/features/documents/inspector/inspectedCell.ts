import type { ProvenanceSource } from './cellProvenance';
import { useSyncExternalStore } from 'react';

/**
 * The cell shown by the History and Info tabs of the document inspector (`UI-25`).
 *
 * ⛔ The store is a module, not a prop: the cell under the cursor is known by the grid's
 * formula bar (`GridFormulaBar` in the lazy `SheetTables` chunk), and the inspector is
 * another lazy chunk. There is no direct link between them (the same technique as
 * `focusStore.ts`/`cellNavigation.ts`). The module is tiny and does NOT pull in either
 * RevoGrid or the grid's React tree, so the `D-132` budget is not affected.
 *
 * ⚠ ONE cell per application — the last one the cursor was placed on. Several grids are
 * mounted on a sheet, and the inspector shows the one the person worked with
 * just now, not the first on the page.
 */
export interface InspectedCell {
  readonly tableInstanceId: number;
  /** The VIEW period (grid slice) — the page address; a cell of another period is not shown to the inspector. */
  readonly periodKey: number;
  /**
   * ✎ LAND-YEAR L7b (plan item 3): the period that OWNS the cell — the monthly column m of a "months in columns" table belongs to
   * period m (``monthColumns`` of the ``submission-target`` response: ``monthNumber`` + ``periodKey``); ``null`` — the column is not
   * monthly (the owner is the view period / year anchor) or the month is not yet known.
   */
  readonly ownerPeriodKey?: number | null;
  readonly rowKey: string;
  readonly rowLabel: string;
  readonly columnCode: string;
  /** `ColumnDto.id` — the address for `GET /audit/cells` (`columnDefId`). */
  readonly columnDefId: number;
  readonly columnHeader: string;
  readonly unitSymbol: string | null;
  readonly dataType: string;
  readonly scale: number | null;
  readonly isCalculated: boolean;
  readonly isReadOnly: boolean;
  /** Value in canonical form; an empty string — not filled in. */
  readonly value: string;
  /** ✎ DOCUX: the cell display when it does not match the record (`Lookup`: the record name, while the record is an id); `null` — matches. */
  readonly valueLabel?: string | null;
  /** ✎ DOCUX: the column's origin from the slice (D-577) — "Calculated by" / "Read by" in Info. */
  readonly provenance?: ProvenanceSource | null;
}

let current: InspectedCell | null = null;
const listeners = new Set<() => void>();

function same(a: InspectedCell | null, b: InspectedCell | null): boolean {
  if (a === null || b === null) return a === b;

  return (Object.keys(a) as (keyof InspectedCell)[]).every((key) => a[key] === b[key]);
}

/**
 * Records the cell under the cursor.
 *
 * ⚠ The same cell with the same value wakes nobody: the formula bar
 * is redrawn more often than the cell changes.
 */
export function publishInspectedCell(cell: InspectedCell | null): void {
  if (same(current, cell)) return;

  current = cell;
  for (const listener of listeners) listener();
}

/** The last cell under the cursor; `null` — the cursor has not yet been placed in the grid. */
export function inspectedCell(): InspectedCell | null {
  return current;
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Hook for the inspector. */
export function useInspectedCell(): InspectedCell | null {
  return useSyncExternalStore(subscribe, inspectedCell, inspectedCell);
}

/** Resets the cell — the document page unmounts or the document changes. */
export function clearInspectedCell(): void {
  publishInspectedCell(null);
}
