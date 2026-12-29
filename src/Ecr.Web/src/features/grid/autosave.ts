import { useSyncExternalStore } from 'react';
import { registerUnsavedSource, UnsavedSettleMs } from '@/shared/ui/unsavedSources';
import { EcrApiError } from '@/api/client';
import { registerHeldEditLookup } from './settleEdits';
import {
  cellKey,
  firstHeldEdit,
  hasPending,
  hasSendablePending,
  markPendingRejected,
  pendingCount,
  pendingSlice,
  pendingSlices,
  sendableEdits,
  subscribePending,
  noteSaveFailed,
} from './pendingStore';

// ⚠ `G1-03`/`G1-04`: failed-save marks live in the edit store (they are reset
// together with it, `resetPending`); from there they serve the savers and the grid.
export { hasFailedSave, noteSaveSucceeded, resetFailedSaves, useFailedSave } from './pendingStore';
import { rejectionMarksOf } from './saveErrors';
import { isSavingInParts } from './saveInParts';
import { type PendingEdit } from './cellPatchRequest';

/**
 * Grid autosave orchestration (`B-35`, `#38`).
 *
 * ⛔ `useCellPatch` for a long time PROMISED in a comment a ~500 ms debounce and saving
 * on tab close — and neither mechanism existed: the only way
 * to save an edit was an explicit `Ctrl+S` or the "Save" button. An operator
 * who closed the tab right after an edit lost it silently: `pending` lived
 * only in component memory.
 *
 * ⚠ Both mechanisms are moved here, not into `DocumentGrid.tsx`, for the same
 * reason as `clipboard.ts`/`undo.ts`: the timer and the `window` listener can be
 * tested directly — with fake timers and the `beforeunload` event — without
 * mounting the grid. The `window` listener and the document's hook are in `documentPending.ts`.
 *
 * ✎ `D14-12`, step 2: a DOCUMENT LEVEL was added to these two pure primitives
 * (lower half of the file). There is now ONE debounce per document, not one for
 * each of the 91 grids, and the save plan no longer belongs to the component that
 * created it. What this cures — `W-02`: the grid's cleanup called
 * `autosaveDebouncer.current.cancel()`, and an edit younger than 500 ms vanished
 * SILENTLY on a sheet switch. The directive rejects both known workarounds
 * outright: `flush()` in the grid cleanup ("nobody to show the result to") and a ban on
 * switching sheets while `pending > 0` ("punishes the user for being fast").
 *
 * ⚠ The primitives stay pure: `createDebouncer` and `registerUnloadFlush` (`documentPending.ts`) know
 * nothing about React or the store, and they are tested directly in the same way
 * (`__tests__/autosave.test.ts`).
 */

/** Deferred call: every new `trigger()` cancels the previous plan. */
interface Debouncer {
  /** Schedules a call after `delayMs` of quiet; the previous plan is cancelled. */
  trigger(): void;
  /** Clears the scheduled call without invoking anything. */
  cancel(): void;
}

/**
 * Autosave debounce.
 *
 * ⚠ A debounce, not throttling: saving on EVERY keystroke means
 * hundreds of requests per row (see `buildRequest` in `useCellPatch.ts`), and
 * saving on a schedule regardless of whether the operator has finished editing
 * the cell means saving a half-finished edit.
 */
export function createDebouncer(callback: () => void, delayMs = 500): Debouncer {
  let handle: ReturnType<typeof setTimeout> | null = null;

  return {
    trigger(): void {
      if (handle !== null) clearTimeout(handle);
      handle = setTimeout(() => {
        handle = null;
        callback();
      }, delayMs);
    },
    cancel(): void {
      if (handle !== null) clearTimeout(handle);
      handle = null;
    },
  };
}

/* ────────────────────────────────────────────────────────────────────────────
 * DOCUMENT level (`D14-12`, step 2).
 * ──────────────────────────────────────────────────────────────────────────── */

/** A slice with unsaved edits — exactly what `pendingSlices()` returns. */
export type PendingSlice = ReturnType<typeof pendingSlices>[number];

/**
 * Who can save a slice AND SHOW the result — the mounted grid.
 *
 * ⚠ It is showing the result, not sending, that makes the grid the privileged
 * saver of its slice: validation rejection, `409` conflict, and markers
 * for required input columns belong to its screen. While it is in place,
 * it does the saving.
 */
type SliceSaver = (edits: readonly PendingEdit[]) => void;

/**
 * Who saves a slice whose grid is NO LONGER on screen.
 *
 * ⛔ This is the answer to `W-02`, and it matches neither of the two variants
 * rejected by the directive: the edit does not die with the component, but it is also
 * not sent on its behalf — the document, which is alive, takes it.
 */
type OrphanSaver = (slice: PendingSlice) => void;

const savers = new Map<string, SliceSaver>();
let orphanSaver: OrphanSaver | null = null;

function keyOfSlice(tableInstanceId: number, periodKey: number): string {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

/**
 * Declares the grid the saver of its slice for as long as it is mounted.
 *
 * @returns Unsubscribe; after it the slice becomes ownerless and the document takes it.
 */
export function registerSliceSaver(
  tableInstanceId: number,
  periodKey: number,
  save: SliceSaver,
): () => void {
  const key = keyOfSlice(tableInstanceId, periodKey);
  savers.set(key, save);

  return () => {
    // ⚠ Only OUR OWN entry: a grid for the same slice may have been mounted again
    // (scroll, key change) BEFORE this cleanup ran — React
    // does not guarantee the order. An unconditional `delete` would remove the saver of the live
    // grid, and its slice would silently move to the ownerless path.
    if (savers.get(key) === save) savers.delete(key);
  };
}

/** Sets the saver of ownerless slices; returns the unset function. */
export function installOrphanSaver(save: OrphanSaver): () => void {
  orphanSaver = save;

  return () => {
    if (orphanSaver === save) orphanSaver = null;
  };
}

/**
 * Autosave debounce — ONE per document.
 *
 * ⛔ The debouncer used to live in each grid (`autosaveDebouncer` in
 * `DocumentGrid.tsx`) and died with it. That is why switching a sheet
 * cost an edit: the save plan belonged to the component, not to the data.
 *
 * ⚠ Module-level, not React state: for exactly the same reason as the store itself
 * (`pendingStore.ts`) — the plan must outlive the unmounting of whoever
 * created it.
 */
const scheduler = createDebouncer(() => {
  flushAutosave();
});

/** Schedules saving of ALL unsaved slices of the document after 500 ms of quiet. */
export function scheduleAutosave(): void {
  scheduler.trigger();
}

/** Clears the plan without saving anything (leaving the document, tests). */
export function cancelAutosave(): void {
  scheduler.cancel();
}

/**
 * Saves everything unsaved IMMEDIATELY: each slice by its own saver.
 *
 * ⚠ The walk goes over the STORE, not over mounted grids: a slice whose grid has vanished
 * from the screen is in the list all the same — and it is the one that reaches `orphanSaver`.
 */
export function flushAutosave(): void {
  scheduler.cancel();

  // ⛔ `V-01`: only what is not held by a server rejection. A rejected edit in a batch
  // means the batch is rejected entirely, together with all the correct edits.
  for (const slice of pendingSlices({ sendableOnly: true })) {
    const saver = savers.get(keyOfSlice(slice.tableInstanceId, slice.periodKey));

    if (saver !== undefined) {
      saver(slice.edits);
      continue;
    }

    // ⚠ The ownerless-slice saver is set by `useDocumentPending` — that is,
    // `DocumentPage`. Its absence means there is no document on screen
    // at all (a component test of the grid alone): there is nowhere to send and no one to send on
    // behalf of, and the edit stays in the store rather than vanishing.
    orphanSaver?.(slice);
  }
}

/* ────────────────────────────────────────────────────────────────────────────
 * Retry after "data busy" (AN-123, `R1-03`/`R2-01`).
 * ──────────────────────────────────────────────────────────────────────────── */

/**
 * Retry backoffs after `409 ECR-DOC-4091 lockTimeout`, ms: 5 → 10 → 20 → 30
 * (then 30). Each is multiplied by a spread of `[0.5, 1)`.
 *
 * ⚠ A backoff, not an immediate retry: the lock is held by a long operation
 * (version transfer — minutes), and every retry occupies a server connection for 15 s
 * of waiting. Without the spread, a hundred tabs that failed together would retry together.
 */
export const BusyRetryDelaysMs: readonly number[] = [5_000, 10_000, 20_000, 30_000];

/**
 * How many times in a row autosave itself retries `503 ECR-SYS-0503 databaseBusy`
 * before handing the matter to a person (R7-Y8 / Y8-02).
 *
 * ⛔ The limit is only for `503`, not for `409 lockTimeout` (AN-123): the lock is held by ANOTHER
 * operation, and it will end. The server also returns `503` on a command timeout (`-2`,
 * `ExceptionHandlingMiddleware.TransientSqlNumbers`), and a timeout can be deterministic
 * for the request ITSELF (a large insert at peak) — then retrying cures nothing, and only
 * holds row locks and pool connections for hours under a neutral "waiting".
 * After the limit the slice becomes "save did not arrive" (`noteSaveFailed`): "Retry save",
 * a failure mark and a question on tab close. Edits are not lost.
 *
 * ⚠ 5 attempts with backoffs 5 → 10 → 20 → 30 → 30 s — over a minute and a half: a transient
 * failure (node switchover, pool drop) passes in that time.
 */
export const DatabaseBusyAutoRetries = 5;

let busyAttempt = 0;
/** Consecutively received `503 databaseBusy` (separate from `busyAttempt`: `409 lockTimeout` has no limit). */
let databaseBusyAttempt = 0;
let busyTimer: ReturnType<typeof setTimeout> | null = null;
const busyListeners = new Set<() => void>();

function notifyBusy(): void {
  for (const listener of busyListeners) listener();
}

/** Whether the document is waiting for a retry after "data busy" (an unobtrusive state for the person). */
export function isBusyRetryWaiting(): boolean {
  return busyTimer !== null;
}

/**
 * Schedules ONE autosave retry with backoff after `lockTimeout`.
 *
 * ⚠ One plan per document: several slices that failed in the same window do not
 * multiply retries — `flushAutosave` carries all slices together.
 *
 * @param retryAfterSeconds The server's `Retry-After`, if it named one: the lower bound of the backoff.
 */
export function scheduleBusyRetry(retryAfterSeconds?: number): void {
  if (busyTimer !== null) return;

  const base = BusyRetryDelaysMs[Math.min(busyAttempt, BusyRetryDelaysMs.length - 1)] ?? 30_000;
  const jittered = base * (0.5 + Math.random() * 0.5);
  // ⛔ Y8-03: `Retry-After` is the LOWER bound, not a replacement for the spread. `max(spread, Retry-After)` with a typical
  // `Retry-After` ≥ the own backoff (5 s vs 2.5–5 s) gave exactly `Retry-After` to all clients:
  // a hundred tabs that failed together would retry together too — which is what the spread was introduced to prevent.
  // Now the spread is added ON TOP of the period named by the server.
  const floor = (retryAfterSeconds ?? 0) * 1000;
  const delay = Math.max(jittered, floor + base * 0.5 * Math.random());

  busyAttempt += 1;
  busyTimer = setTimeout(() => {
    busyTimer = null;
    notifyBusy();
    flushAutosave();
  }, delay);
  notifyBusy();
}

/**
 * Slices waiting for a retry after "data busy" (Y8-04): key `tableInstanceId:periodKey`.
 * There is ONE retry plan per document, but individual slices wait for it.
 */
const busySlices = new Set<string>();

/** Clears the retry plan and resets the backoff: the document is closed (or nobody is waiting for a retry any more). */
export function clearBusyRetry(): void {
  const wasWaiting = busyTimer !== null || busyAttempt > 0;

  if (busyTimer !== null) clearTimeout(busyTimer);
  busyTimer = null;
  busyAttempt = 0;
  databaseBusyAttempt = 0;
  busySlices.clear();

  if (wasWaiting) notifyBusy();
}

/**
 * A SLICE save succeeded: removes it from the retry waiters (Y8-04).
 *
 * ⛔ Until now the success of any slice called `clearBusyRetry()` — a global one. Slice A got
 * `503`/`409 lockTimeout` (retry scheduled), slice B of the same document was saved
 * and A's plan was cancelled: its edits stayed unsaved without a retry and without any
 * mark, until the next input. Now the plan is cleared only when no slice
 * is waiting for a retry.
 */
export function noteBusyRetryResolved(tableInstanceId: number, periodKey: number): void {
  busySlices.delete(keyOfSlice(tableInstanceId, periodKey));

  // ⚠ A slice whose edits have already vanished from the store (rejected, reset) is not waiting for a retry.
  for (const key of [...busySlices]) {
    const [table, period] = key.split(':').map(Number) as [number, number];
    if (pendingSlice(table, period).size === 0) busySlices.delete(key);
  }

  if (busySlices.size === 0) clearBusyRetry();
}

function subscribeBusy(listener: () => void): () => void {
  busyListeners.add(listener);

  return () => {
    busyListeners.delete(listener);
  };
}

/** The "waiting for the data to free up" state — for the grid indicator. */
export function useBusyRetryWaiting(): boolean {
  return useSyncExternalStore(subscribeBusy, isBusyRetryWaiting, isBusyRetryWaiting);
}

/**
 * Holds the batch's rejected edits and delivers the rest (`V-01`).
 *
 * ⛔ Shared by both savers — the grid and the ownerless slice: if they diverged,
 * the rule "a rejection does not block the others" would apply only to a mounted grid.
 *
 * ⚠ A retry is SCHEDULED if the batch contained edits the rejection did not concern:
 * they are correct, but the server rejected them together with the bad one, and without a retry they
 * would wait for the operator's next edit — or a reload, that is, vanish.
 * There is no looping: each such rejection marks at least one edit
 * (`rejectionMarksOf`), so the next batch is smaller each time.
 *
 * @returns Whether at least one edit was marked.
 */
export function holdRejectedEdits(
  tableInstanceId: number,
  periodKey: number,
  error: unknown,
  attempted: readonly PendingEdit[],
): boolean {
  // ⛔ AN-123 (`R1-03`/`R2-01`): "data busy" holds nothing — edits stay
  // eligible for sending (and for the tab-close beacon), and the retry goes by itself.
  if (error instanceof EcrApiError && error.isTransientBusy) {
    busySlices.add(keyOfSlice(tableInstanceId, periodKey));

    // ⛔ R7-Y8 / Y8-02: `503 databaseBusy` is not unbounded. After the limit the retry plan
    // is cleared and the slice is marked "save did not arrive": the person sees the failure and
    // "Retry save" instead of an eternal "waiting". Edits stay eligible for sending.
    if (error.problem.errorCode === 'ECR-SYS-0503') {
      databaseBusyAttempt += 1;

      // ⚠ We do not clear someone else's plan (the `409 lockTimeout` retry of another slice): it will deliver
      // this slice too, and the failure will repeat by the same path.
      if (databaseBusyAttempt > DatabaseBusyAutoRetries) {
        busySlices.delete(keyOfSlice(tableInstanceId, periodKey));
        noteSaveFailed(tableInstanceId, periodKey);

        return false;
      }
    }

    scheduleBusyRetry(error.problem.retryAfterSeconds);

    return false;
  }

  // Y8-04: a slice that failed in a DIFFERENT way no longer waits for a "busy" retry.
  busySlices.delete(keyOfSlice(tableInstanceId, periodKey));

  // ⛔ `G1-03`: a failure that held nothing (network, `5xx`, `4xx` without
  // marks) leaves edits "eligible for sending" — and closing the tab must
  // ask about them rather than trust the beacon.
  const marks = rejectionMarksOf(error, attempted);
  if (marks.length === 0) {
    noteSaveFailed(tableInstanceId, periodKey);

    return false;
  }

  if (markPendingRejected(tableInstanceId, periodKey, marks) === 0) {
    noteSaveFailed(tableInstanceId, periodKey);

    return false;
  }

  const sent = new Set(attempted.map((edit) => cellKey(edit)));
  const innocent = sendableEdits(tableInstanceId, periodKey).some((edit) => sent.has(cellKey(edit)));
  if (innocent) scheduleAutosave();

  return true;
}

/**
 * How long to wait for a save to SETTLE (`D14-12`, step 3).
 *
 * ⚠ This is not the debounce: `flushAutosave()` has already cleared it. This is exactly the round-trip time to the
 * server and back — hence three seconds, not one and a half: a "failed
 * to save" dialog on a slow network, where everything will in fact be saved, teaches the
 * user to press "leave" without reading, which breaks exactly what
 * the dialog exists for.
 */
const AutosaveSettleMs = UnsavedSettleMs;

/** The longest exit wait while a batch is going in parts (`flushAutosaveAndSettle`, PSS-17). */
export const PartsSettleCeilingMs = 120_000;

/** Grid identifier in the registry of unsaved-change sources (`unsavedSources.ts`). */
export const GridUnsavedSourceId = 'grid';

/**
 * Saves everything unsaved and waits for the result.
 *
 * ⛔ The success criterion is an EMPTY store, not a server response, and this is deliberate.
 * The slice saver remains the grid (`registerSliceSaver`), because it is the one that must show
 * validation rejection and conflicts; its `save()` returns nothing and cannot
 * return anything — the saver contract is synchronous. Instead SUCCESS in this system has one
 * shared trace: confirmed rows vanish from the store (`discardPendingRows`),
 * while a rejection leaves them in place. So we have to wait not for a promise but for a fact.
 *
 * ⚠ Hence the timeout: "edits still in place" means both "the server rejected" and "the request
 * is still in flight", and there is no way to tell them apart from outside. After `timeoutMs` of silence we
 * call it a failure — and that is the safe side of the error: the user stays
 * where their data is, instead of leaving with it into nowhere.
 *
 * @returns `true` — nothing unsaved remains; `false` — something remains.
 */
async function flushAutosaveAndSettle(
  timeoutMs: number = AutosaveSettleMs,
): Promise<boolean> {
  flushAutosave();

  // The saver may have worked synchronously (test, cache) — there is nothing to wait for.
  if (!hasPending()) return true;

  // ⛔ AN-28 P2-1: only the edits held by a rejection remain — nobody carries them
  // (`V-01`), and the "empty store" will never come. Previously this waited the whole
  // timeout (3 s) silently, and the result was the same: `false`.
  if (!hasSendablePending()) return false;

  return await new Promise<boolean>((resolve) => {
    let unsubscribe: (() => void) | null = null;

    const stop = (): void => {
      unsubscribe?.();
      unsubscribe = null;
    };

    // ⛔ PSS-17 (review L10, L2): a batch in parts (up to ~6 s per part) does not fit in 3 s, and leaving the page
    // asked "leave without saving?" in the middle of a save that is running and visible (the "saved X of Y" toast). While the batch is going,
    // we wait further — but no longer than `PartsSettleCeilingMs`: a hung request does not hold the person on the page forever.
    const started = Date.now();
    let timer: ReturnType<typeof setTimeout>;
    const expire = (): void => {
      if (isSavingInParts() && Date.now() - started < PartsSettleCeilingMs) {
        timer = setTimeout(expire, timeoutMs);
        return;
      }
      stop();
      resolve(false);
    };
    timer = setTimeout(expire, timeoutMs);

    // ⚠ Settled when there is nothing left to CARRY: the rest (if any) are edits
    // held by a rejection, and waiting for them further would mean staying silent until the timeout.
    const settle = (): void => {
      if (hasSendablePending()) return;

      clearTimeout(timer);
      stop();
      resolve(!hasPending());
    };

    unsubscribe = subscribePending(settle);

    // ⚠ One more check AFTER subscribing: between the `hasPending()` above and this line
    // a synchronous saver could have emptied the store, and its notification would have passed
    // by the not-yet-installed listener — the promise would never resolve.
    settle();
  });
}

/**
 * The grid declares itself a source of unsaved changes for `UnsavedGuard`.
 *
 * ⚠ At module level, not in the grid mount: the edit store is module-level and
 * outlives grid unmounting (`pendingStore.ts`), so the source must
 * live just as long. The module is loaded together with any page that
 * can create an edit — there can be no edits earlier.
 */
registerUnsavedSource(GridUnsavedSourceId, {
  hasUnsaved: hasPending,
  unsavedCount: pendingCount,
  flush: flushAutosaveAndSettle,
});

// AN-28 P2-1: document actions name the held cell - from the same store.
registerHeldEditLookup(firstHeldEdit);
