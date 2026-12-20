import { useSyncExternalStore } from 'react';
import type { FocusedCell } from './selection';

/**
 * Focus cell - a separate store outside `DocumentGrid` state (`UI-08`).
 *
 * ⛔ Why not `useState` in the grid. The formula bar must update on EVERY cursor
 * move - while `DocumentGrid` on each of its renders rebuilds the column
 * description (`gridColumns`, up to 60 columns with closures for each) and the row
 * model. Keeping focus in grid state would mean paying this price on every
 * keyboard arrow on a 500×60 table. So focus goes around the grid's React tree:
 * a DOM listener publishes it (`trackFocusedCell`), and exactly the
 * component that needs it reads it - `GridFormulaBar`.
 *
 * ⛔ The key is a SLICE (`tableInstanceId:periodKey`), not the whole module. A sheet
 * has several grids mounted at once (`SheetTables.tsx` mounts them on
 * scroll); a single global focus would show in ALL formula bars
 * the cell of the grid that was clicked last. Same key and for the same
 * reason as in `pendingStore.ts`.
 *
 * ⚠ The store is a module, not a context: the subscription must survive grid
 * redraws, while a context dies with its provider.
 */

/** Slice key within the document. */
type SliceKey = string;

function sliceKey(tableInstanceId: number, periodKey: number): SliceKey {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

const focused = new Map<SliceKey, FocusedCell>();
/** The slice where the cursor was placed LAST (N3-02); `null` - nowhere yet. */
let lastSlice: SliceKey | null = null;
const listeners = new Set<() => void>();

function notify(): void {
  for (const listener of listeners) listener();
}

/** Subscription to any focus change; returns an unsubscribe. */
export function subscribeFocus(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/**
 * Focus cell of this slice; `null` - the cursor has not been placed in the grid yet.
 *
 * ⚠ The reference is STABLE until the focus changes: `useSyncExternalStore`
 * compares snapshots by reference and on a new object each time throws
 * "getSnapshot should be cached" along with infinite redrawing.
 */
export function focusedCell(tableInstanceId: number, periodKey: number): FocusedCell | null {
  return focused.get(sliceKey(tableInstanceId, periodKey)) ?? null;
}

/**
 * Records the focus cell of a slice.
 *
 * ⚠ Republishing the SAME cell wakes nobody: RevoGrid sends
 * `focuscell` even when the coordinates did not change (a repeated click into the same
 * cell, leaving the editor), and every such notification would redraw the
 * formula bar with no change on the screen.
 */
export function publishFocus(
  tableInstanceId: number,
  periodKey: number,
  cell: FocusedCell | null,
): void {
  const key = sliceKey(tableInstanceId, periodKey);
  const current = focused.get(key) ?? null;

  // ⛔ N3-02: "last" is the one whose cursor was placed LAST, even when
  // the cell is the same (a click back into grid A after grid B). Clearing focus (`null`)
  // does not change "last": a click into the inspector takes focus from the grid, and the inspector
  // tab must not go dark because of it.
  const lastChanged = cell !== null && lastSlice !== key;
  if (cell !== null) lastSlice = key;

  if (current === null && cell === null) return;

  if (
    current !== null &&
    cell !== null &&
    current.rowIndex === cell.rowIndex &&
    current.columnIndex === cell.columnIndex
  ) {
    if (lastChanged) notify();

    return;
  }

  if (cell === null) focused.delete(key);
  else focused.set(key, cell);

  notify();
}

/**
 * Slice where the cursor was placed last (N3-02); `null` - nowhere yet.
 *
 * ⚠ The formula bar of every mounted grid publishes the cell to the inspector, and without
 * this key the "last" would stay the grid that rendered later (after
 * recalculation - a hidden table), not the one the person is working in.
 */
export function lastFocusedSlice(): string | null {
  return lastSlice;
}

/** Whether this slice is the one where the cursor was placed last; with subscription. */
export function useIsLastFocusedSlice(tableInstanceId: number, periodKey: number): boolean {
  const key = sliceKey(tableInstanceId, periodKey);

  return useSyncExternalStore(
    subscribeFocus,
    () => lastSlice === key,
    () => lastSlice === key,
  );
}

/**
 * Resets the whole module.
 *
 * ⚠ For tests: the store is a module and survives the end of a test just like
 * `pendingStore.resetPending` - the focus of one scenario would otherwise leak into the
 * next.
 */
export function resetFocus(): void {
  focused.clear();
  lastSlice = null;
  notify();
}

/** Focus cell of this slice, with subscription to changes. */
export function useFocusedCell(tableInstanceId: number, periodKey: number): FocusedCell | null {
  return useSyncExternalStore(
    subscribeFocus,
    () => focusedCell(tableInstanceId, periodKey),
    () => focusedCell(tableInstanceId, periodKey),
  );
}
