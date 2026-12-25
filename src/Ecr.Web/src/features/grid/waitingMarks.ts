import { useSyncExternalStore } from 'react';

/**
 * Cells whose source has another value than the approved one, for the corner mark of the grid, and how many wait in each month, for the
 * month strip. The Issues model publishes them (`useDocumentIssues`): one list, one count.
 */
export interface WaitingMarks {
  /** `waitingTableKey` → `waitingCellKey` of its cells. */
  readonly cells: ReadonlyMap<string, ReadonlySet<string>>;
  readonly months: ReadonlyMap<number, number>;
  /** `waitingTableKey` → `waitingCellKey` → why the cell has no number of the year (`yearMissing`). */
  readonly empty: ReadonlyMap<string, ReadonlyMap<string, string>>;
}

/** Address of a cell inside its table. */
export const waitingCellKey = (rowKey: string, columnCode: string): string => `${rowKey}|${columnCode}`;

/** Address of a table: not its instance, a yearly sheet shows the cells of all its months. */
export const waitingTableKey = (sheetCode: string, tableCode: string, sheetCopyId: number | null): string =>
  `${sheetCode}|${tableCode}|${sheetCopyId === null ? '' : String(sheetCopyId)}`;

const None: WaitingMarks = { cells: new Map(), months: new Map(), empty: new Map() };
const NoCells: ReadonlySet<string> = new Set();
const NoReasons: ReadonlyMap<string, string> = new Map();
let snapshot: WaitingMarks = None;
const listeners = new Set<() => void>();

export function publishWaitingMarks(next: WaitingMarks | null): void {
  const value = next === null || (next.cells.size === 0 && next.months.size === 0 && next.empty.size === 0) ? None : next;
  if (value === snapshot) return;
  snapshot = value;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Marked cells of one table (a stable reference until the list changes). */
export function useWaitingCells(tableKey: string | null): ReadonlySet<string> {
  const read = (): ReadonlySet<string> => (tableKey === null ? NoCells : (snapshot.cells.get(tableKey) ?? NoCells));

  return useSyncExternalStore(subscribe, read, read);
}

/** Why cells of one table have no number of the year (a stable reference until the list changes). */
export function useEmptyYearCells(tableKey: string | null): ReadonlyMap<string, string> {
  const read = (): ReadonlyMap<string, string> => (tableKey === null ? NoReasons : (snapshot.empty.get(tableKey) ?? NoReasons));

  return useSyncExternalStore(subscribe, read, read);
}

export function useWaitingMonths(): ReadonlyMap<number, number> {
  return useSyncExternalStore(subscribe, () => snapshot.months, () => snapshot.months);
}
