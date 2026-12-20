import type { PendingEdit } from './useCellPatch';

/**
 * Edits whose `PATCH` is currently IN FLIGHT - at the DOCUMENT level (`AN-104`: `D1-01`, `D1-03`).
 *
 * ⛔ Until now the "in flight" registry lived only in the grid (`useRef` in `DocumentGrid`), and only
 * it could see it. This caused two defects:
 * - `D1-01`: a second request into the same row while the first was flying took the version from the cache,
 *   which only the first's response would bump - and got a `409` on its own edits
 *   (and the ownerless slice, `saveOrphanSlice`, had no deduplication at all);
 * - `D1-03`: the tab-close beacon carried cells already in flight with the old version -
 *   a `409` rejected the whole batch together with newer edits, silently.
 *
 * ⚠ Module-level, not React state - for the same reason as `pendingStore.ts`: a request
 * outlives the unmounting of the grid that sent it.
 */

/** Cell key - the same as `cellKey` in `pendingStore.ts` (`rowKey:columnCode`). */
type CellKey = string;

function cellKey(edit: Pick<PendingEdit, 'rowKey' | 'columnCode'>): CellKey {
  return `${edit.rowKey}:${edit.columnCode}`;
}

const bySlice = new Map<string, Map<CellKey, PendingEdit>>();

/** Who waits until rows are freed (deferred edits, `deferUntilInFlightSettles`). */
const waiting = new Set<() => void>();

function keyOfSlice(tableInstanceId: number, periodKey: number): string {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

/**
 * Marks edits as sent.
 *
 * @returns Mark removal - ONLY of its own entries: the same cell may have meanwhile
 * been sent by a newer request, and its entry is foreign to this call.
 */
export function beginInFlight(
  tableInstanceId: number,
  periodKey: number,
  edits: readonly PendingEdit[],
): () => void {
  const key = keyOfSlice(tableInstanceId, periodKey);
  const cells = bySlice.get(key) ?? new Map<CellKey, PendingEdit>();
  bySlice.set(key, cells);

  for (const edit of edits) cells.set(cellKey(edit), edit);

  return () => {
    for (const edit of edits) {
      const k = cellKey(edit);
      if (cells.get(k) === edit) cells.delete(k);
    }

    if (cells.size === 0 && bySlice.get(key) === cells) bySlice.delete(key);

    // ⚠ Any release wakes those who were waiting: the retry itself checks whether its
    // rows are already free, and defers again if needed.
    const callbacks = [...waiting];
    waiting.clear();
    for (const callback of callbacks) callback();
  };
}

/**
 * Edit of a cell whose `PATCH` is in flight; `undefined` - nothing in flight.
 *
 * ⛔ `G1-02`: "returning to the saved value" while another value of the same
 * cell is in flight is not a cancellation but a NEW edit: the server is about to accept what is in flight.
 */
export function inFlightEdit(
  tableInstanceId: number,
  periodKey: number,
  cell: Pick<PendingEdit, 'rowKey' | 'columnCode'>,
): PendingEdit | undefined {
  return bySlice.get(keyOfSlice(tableInstanceId, periodKey))?.get(cellKey(cell));
}

/** Slice rows for which a request is currently in flight. */
export function inFlightRowKeys(tableInstanceId: number, periodKey: number): ReadonlySet<string> {
  const cells = bySlice.get(keyOfSlice(tableInstanceId, periodKey));

  return new Set(cells === undefined ? [] : [...cells.values()].map((edit) => edit.rowKey));
}

/** Whether at least one document request is currently in flight. */
export function hasInFlight(): boolean {
  for (const cells of bySlice.values()) if (cells.size > 0) return true;

  return false;
}

/**
 * LIVE-REFRESH B3: a promise that resolves when the document has no request left in flight.
 *
 * ⛔ Re-reading the slice while our own `PATCH` is in flight could read a snapshot BEFORE it, while the `PATCH`
 * response (which has already removed the edit from the store) arrives earlier: the saved value would vanish from the screen.
 */
export function whenInFlightSettles(): Promise<void> {
  return new Promise((resolve) => {
    const check = (): void => {
      if (hasInFlight()) waiting.add(check);
      else resolve();
    };
    check();
  });
}

/** Retry the deferred once any request in flight is freed. */
export function deferUntilInFlightSettles(retry: () => void): void {
  waiting.add(retry);
}

/**
 * Splits edits into those that can be sent now and those whose row is already in flight.
 *
 * ⛔ `D1-01`: a row whose `PATCH` is in flight is not sent a second time - the cached version is
 * still old, and only the first request's response will update it. Edits of the other rows go as
 * before (§10.2: two simultaneous requests for DIFFERENT rows are intended behaviour).
 *
 * @param exempt Rows whose version the caller named itself ("Keep mine"): for them the cache
 * is not the version source, and there is no reason to defer them.
 */
export function splitByInFlight(
  tableInstanceId: number,
  periodKey: number,
  edits: readonly PendingEdit[],
  exempt?: ReadonlyMap<string, string>,
): { now: PendingEdit[]; deferred: PendingEdit[] } {
  const busy = inFlightRowKeys(tableInstanceId, periodKey);
  const now: PendingEdit[] = [];
  const deferred: PendingEdit[] = [];

  for (const edit of edits) {
    if (busy.has(edit.rowKey) && exempt?.has(edit.rowKey) !== true) deferred.push(edit);
    else now.push(edit);
  }

  return { now, deferred };
}

/**
 * Reset together with the edit store (`resetPending`: leaving the document, tests).
 *
 * ⚠ Requests still in flight then remove their marks as a no-op: their map
 * is already detached from the registry.
 */
export function resetInFlight(): void {
  bySlice.clear();
  waiting.clear();
}
