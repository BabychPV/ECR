import { useSyncExternalStore } from 'react';
import type { GridSelection } from './selection';

/**
 * The selected grid range is a separate store outside the `DocumentGrid` state
 * (UI-23, the grid status bar), by the same technique and for the same reason
 * as `focusStore.ts`: grid state on every selection move would rebuild the column
 * description; the store wakes exactly `GridStatusBar`.
 *
 * ⚠ The key is the slice (`tableInstanceId:periodKey`): several grids are mounted
 * on a sheet, and each has its own selection.
 */

type SliceKey = string;

function sliceKey(tableInstanceId: number, periodKey: number): SliceKey {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

const selected = new Map<SliceKey, GridSelection['range']>();
const listeners = new Set<() => void>();

/** Subscription to any selection change; returns an unsubscribe function. */
export function subscribeSelection(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** The selected rectangle of the slice; `null` — there has been no selection yet. The reference is stable. */
export function selectedRange(tableInstanceId: number, periodKey: number): GridSelection['range'] | null {
  return selected.get(sliceKey(tableInstanceId, periodKey)) ?? null;
}

/** Records the slice selection; the same rectangle wakes nobody. */
export function publishSelection(
  tableInstanceId: number,
  periodKey: number,
  range: GridSelection['range'] | null,
): void {
  const key = sliceKey(tableInstanceId, periodKey);
  const current = selected.get(key) ?? null;

  if (current === null && range === null) return;

  if (
    current !== null &&
    range !== null &&
    current.fromRow === range.fromRow &&
    current.toRow === range.toRow &&
    current.fromColumn === range.fromColumn &&
    current.toColumn === range.toColumn
  ) {
    return;
  }

  if (range === null) selected.delete(key);
  else selected.set(key, range);

  for (const listener of listeners) listener();
}

/** The slice selection for a component. */
export function useSelectedRange(tableInstanceId: number, periodKey: number): GridSelection['range'] | null {
  return useSyncExternalStore(
    subscribeSelection,
    () => selectedRange(tableInstanceId, periodKey),
    () => selectedRange(tableInstanceId, periodKey),
  );
}
