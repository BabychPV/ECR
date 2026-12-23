import { useEffect, useRef, useSyncExternalStore } from 'react';
import type { TableSliceDto } from '@/api/types';
import { sliceReadAt } from './sliceReadTime';

/**
 * What the tables on the screen really show: the calculation chip in the header says «previous results shown» until the rows in every visible
 * table were read after the month was recalculated. One entry for a mounted visible grid; it goes away with the grid.
 */
export interface DrawnTable {
  readonly documentId: number;
  readonly periodKey: number;
  /** When the read of the rows on the screen began (`sliceReadAt`). */
  readonly readAt: number;
  /** Why newer rows are not on the screen: they wait for the cell editor to close, or could not be read. */
  readonly problem: 'held' | 'notRead' | null;
}

const tables = new Map<number, DrawnTable>();
const listeners = new Set<() => void>();
let snapshot: readonly DrawnTable[] = [];

function changed(): void {
  snapshot = [...tables.values()];
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** The visible tables, as they are drawn now. */
export function useDrawnTables(): readonly DrawnTable[] {
  return useSyncExternalStore(subscribe, () => snapshot);
}

/** A grid says what it shows. */
export function useReportDrawnTable(table: {
  readonly documentId: number;
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly hidden: boolean;
  readonly slice: TableSliceDto | undefined;
  /** The rows of `slice` are in the grid; `false` - they wait for the cell editor, the previous ones are shown. */
  readonly drawn: boolean;
  /** The last read failed. */
  readonly failed: boolean;
}): void {
  const { documentId, tableInstanceId, periodKey, hidden, slice, drawn, failed } = table;
  const shownReadAt = useRef(0);
  const readAt = slice === undefined ? null : sliceReadAt(slice);

  useEffect(() => {
    if (readAt === null) return;
    if (drawn) shownReadAt.current = readAt;
    if (hidden) return;
    const next: DrawnTable = { documentId, periodKey, readAt: shownReadAt.current, problem: failed ? 'notRead' : drawn ? null : 'held' };
    const known = tables.get(tableInstanceId);
    if (known !== undefined && known.documentId === documentId && known.periodKey === periodKey && known.readAt === next.readAt && known.problem === next.problem) return;
    tables.set(tableInstanceId, next);
    changed();
  }, [documentId, tableInstanceId, periodKey, hidden, readAt, drawn, failed]);

  useEffect(() => {
    if (hidden) return undefined;
    return () => {
      if (tables.delete(tableInstanceId)) changed();
    };
  }, [hidden, tableInstanceId]);
}
