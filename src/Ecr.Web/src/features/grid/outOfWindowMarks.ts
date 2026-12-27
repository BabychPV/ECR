import { useCallback, useMemo, useSyncExternalStore } from 'react';

/**
 * Cells written under the `Warn` policy outside the access window (`FR-2.16`, `D-239`).
 *
 * ⚠ The source is exactly `PatchCellsResponse.outOfWindow` (addresses `rowKey:columnCode`,
 * the same format as `cellKey` in `permissions.ts`); the server writes the same
 * mark into `aud.CellChange.IsOutOfWindow`, so the icon on the grid and the change-log row
 * say the same thing.
 *
 * ⛔ The module is NOT statically imported from the `DocumentPage` graph (`D-132`, the route
 * budget): `useCellPatch.ts` pulls it via `import()` only when the
 * response actually named such cells, and it is statically taken only by
 * `DocumentGrid` — which lives in the lazy grid chunk anyway.
 *
 * ⚠ The marks of a slice are only added: an edit outside the window stays such after the
 * next save of the same cell. I20: a tab is open for days, so the slices written last are
 * kept (`MaxSlices`) and those on the screen; for the others the server says it, see below.
 *
 * ⛔ After a reload the icon comes from the SLICE
 * (`TableSliceDto.outOfWindowCells`: cells whose last change in
 * `aud.CellChange` is outside the window). Until then it lived only in tab memory and vanished
 * after F5, although the change log remembered it. `useOutOfWindowMarks` merges both
 * sources: the slice — what was before the page opened, the `PATCH` responses — what was
 * written after.
 */

const marks = new Map<string, ReadonlySet<string>>();
const listeners = new Set<() => void>();
/** How many grids show a slice. */
const shown = new Map<string, number>();
const MaxSlices = 100;
const Empty: ReadonlySet<string> = new Set();

function sliceKey(tableInstanceId: number, periodKey: number): string {
  return `${tableInstanceId}:${periodKey}`;
}

/** Adds the addresses from the `PATCH` response to the slice marks and wakes the subscribed grids. */
export function recordOutOfWindow(
  tableInstanceId: number,
  periodKey: number,
  cells: readonly string[],
): void {
  if (cells.length === 0) return;

  const key = sliceKey(tableInstanceId, periodKey);

  // ⚠ A new `Set`, not a mutation of the existing one: `useSyncExternalStore` compares
  // snapshots by reference, and a mutated set would not redraw the grid.
  const known = marks.get(key) ?? Empty;
  marks.delete(key); // The slice written last stands last.
  marks.set(key, new Set([...known, ...cells]));
  for (const oldest of marks.keys()) {
    if (marks.size <= MaxSlices) break;
    if (oldest !== key && !shown.has(oldest)) marks.delete(oldest);
  }
  for (const listener of listeners) listener();
}

/** Slice marks; the same object until they change. */
export function outOfWindowMarksOf(
  tableInstanceId: number,
  periodKey: number,
): ReadonlySet<string> {
  return marks.get(sliceKey(tableInstanceId, periodKey)) ?? Empty;
}

function subscribe(key: string, listener: () => void): () => void {
  listeners.add(listener);
  shown.set(key, (shown.get(key) ?? 0) + 1);

  return () => {
    listeners.delete(listener);
    const left = (shown.get(key) ?? 1) - 1;
    if (left === 0) shown.delete(key);
    else shown.set(key, left);
  };
}

/**
 * Merging the slice marks with the `PATCH` responses of this tab.
 *
 * ⚠ Returns `recorded` as the same object when the slice adds nothing: the grid
 * memoizes columns by reference, and a new `Set` on every render would rebuild
 * them for no reason.
 */
export function mergeOutOfWindow(
  fromSlice: readonly string[] | null | undefined,
  recorded: ReadonlySet<string>,
): ReadonlySet<string> {
  if (fromSlice == null || fromSlice.length === 0) return recorded;

  return new Set([...fromSlice, ...recorded]);
}

/**
 * Slice marks for the grid; redraws it as soon as a new response arrives.
 *
 * @param fromSlice `TableSliceDto.outOfWindowCells` — marks stored
 *   by the server; they are what survives a page reload.
 */
export function useOutOfWindowMarks(
  tableInstanceId: number,
  periodKey: number,
  fromSlice?: readonly string[] | null,
): ReadonlySet<string> {
  const snapshot = (): ReadonlySet<string> =>
    outOfWindowMarksOf(tableInstanceId, periodKey);

  const key = sliceKey(tableInstanceId, periodKey);
  const subscribeSlice = useCallback((listener: () => void) => subscribe(key, listener), [key]);
  const recorded = useSyncExternalStore(subscribeSlice, snapshot, snapshot);

  return useMemo(() => mergeOutOfWindow(fromSlice, recorded), [fromSlice, recorded]);
}

/** For tests only: resets the module state between cases. */
export function resetOutOfWindowMarks(): void {
  marks.clear();
}
