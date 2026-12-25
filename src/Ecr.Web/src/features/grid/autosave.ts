import { refreshRequiredInputsAfterSave } from './requiredInputsServer';
import { useEffect, useSyncExternalStore } from 'react';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { showApiError } from '@/shared/ui/notify';
import { hasUnsavedChangesExcept, registerUnsavedSource, UnsavedSettleMs } from '@/shared/ui/unsavedSources';
import { EcrApiError, isSessionClosed, onBeforeLoginRedirect } from '@/api/client';
import { recordLostEdits, recordUnconfirmedEdits, undoLeaveTrace } from './lostEdits';
import { resetConfirmed } from './confirmedEdits';
import { resetOverrideReasons } from './overrideReasons';
import { registerHeldEditLookup } from './settleEdits';
import {
  cellKey,
  discardPendingRows,
  firstHeldEdit,
  hasPending,
  hasSendablePending,
  markPendingRejected,
  openDocument,
  pendingCount,
  pendingSlice,
  pendingSlices,
  replacePendingSlice,
  resetPending,
  sendableEdits,
  subscribePending,
  hasFailedSendable,
  noteSaveFailed,
  noteSaveSucceeded,
  resetFailedSaves,
} from './pendingStore';

// ⚠ `G1-03`/`G1-04`: failed-save marks live in the edit store (they are reset
// together with it, `resetPending`); from there they serve the savers and the grid.
export { hasFailedSave, noteSaveSucceeded, resetFailedSaves, useFailedSave } from './pendingStore';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellsRequest, PatchCellsResponse, TableSliceDto } from '@/api/types';
import { afterSaved } from './afterSaved';
import { withKnownVersions } from './knownVersions';
import { loadedSliceOf, sliceForRows } from './paging/pagedRows';
import { computedEditsOf, rejectionMarksOf } from './saveErrors';
import { beginInFlight, deferUntilInFlightSettles, hasInFlight, splitByInFlight } from './inFlightEdits';
import { isSavingInParts, saveInParts, type PartResult } from './saveInParts';
import {
  applyPatchLocally,
  bodyBytes,
  refreshStaleness,
  buildRequest,
  keepaliveRoom,
  patchCells,
  sendPatchBeacon,
  type PendingEdit,
} from './cellPatchRequest';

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
 * mounting the grid.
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
 * ⚠ The primitives stay pure: `createDebouncer` and `registerUnloadFlush` know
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

/**
 * Registers the last chance to save unsaved edits before the tab closes.
 *
 * ⚠ `beforeunload` does not wait for `fetch`: the page unloads regardless
 * of whether the request had time to arrive. The only reliable way to deliver the data is
 * a `keepalive` request (`sendPatchBeacon` in `useCellPatch.ts`), not a promise,
 * which nobody here waits for and nobody can wait for.
 *
 * ⛔ `event.preventDefault()` is NOT called here, and the "leave
 * page?" dialog does not appear. The goal of autosave is to remove the very need
 * to ask the operator, not to replace an explicit save with a warning that people
 * habitually dismiss without reading.
 *
 * @returns An unsubscribe function — removes the listener on unmount.
 */
export function registerUnloadFlush(
  isPending: () => boolean,
  flush: () => boolean | void,
  onLeave?: () => void,
): () => void {
  // L8-08 ("Leave"): the browser asks "Leave page?" AFTER the handler, and we do not know the answer.
  // "Stay" - the regular `setTimeout` collection continues (`flush` schedules it). "Leave" - the tab disappears,
  // the timer may not make it (or a collection that started during the dialog is cut off by the unload), and
  // there was no beacon. So we ask the question here, and the beacon goes with `pagehide` (fires only when the
  // page really leaves) and takes what is STILL in the store: whatever was saved was collected by the timer and removed.
  // `asked` arms `pagehide` only after the question - without it the beacon would go a second time (the path without
  // the question has already sent it in `beforeunload`). "Stay" does not fire `pagehide` at all, and
  // every new `beforeunload` recomputes the flag.
  let asked = false;

  const handler = (event: BeforeUnloadEvent): void => {
    asked = false;
    // AN-39/L8-08: `flush` returns `true` if something remains that cannot be sent
    // (held rejected edits) - then the only honest protection is the browser's native question.
    if (isPending() && flush() === true) {
      event.preventDefault();
      event.returnValue = '';
      asked = true;
    }
  };

  const pageHide = (): void => {
    if (!asked) return;
    asked = false;
    onLeave?.();
  };

  window.addEventListener('beforeunload', handler);
  window.addEventListener('pagehide', pageHide);

  return () => {
    window.removeEventListener('beforeunload', handler);
    window.removeEventListener('pagehide', pageHide);
  };
}

/* ────────────────────────────────────────────────────────────────────────────
 * DOCUMENT level (`D14-12`, step 2).
 * ──────────────────────────────────────────────────────────────────────────── */

/** A slice with unsaved edits — exactly what `pendingSlices()` returns. */
type PendingSlice = ReturnType<typeof pendingSlices>[number];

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
function installOrphanSaver(save: OrphanSaver): () => void {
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
function flushAutosave(): void {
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
const GridUnsavedSourceId = 'grid';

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

/**
 * Saves an ownerless slice on behalf of the DOCUMENT.
 *
 * ⚠ Result: on success the edits vanish from the store and land in the slice cache, so
 * returning to the sheet shows what was entered; on failure — a toast (`showApiError`), because
 * the grid banner it was addressed to is no longer on screen. The shared document
 * banner is the next step of `D14-12` (`saveError`/`conflicts` at the document
 * level); until it exists, staying silent about a failure is not acceptable at all.
 */
async function saveOrphanSlice(
  queryClient: QueryClient,
  documentId: number,
  slice: PendingSlice,
): Promise<void> {
  // ⛔ AN-104 (`D1-01`): a row whose request is already in flight is not sent a second time — the version in
  // the cache is still old, and the store would answer `409` to its own edit. Until now this path
  // did not even have deduplication by value. The deferred part will be repeated by autosave
  // as soon as the in-flight request frees up.
  // ⛔ Live pass 10.11: an edit of a computed cell is not sent (the server would reject the whole batch) — it stays
  // marked with a reason, as in the grid (`computedEditsOf`).
  // ✎ Paging (DESIGN §3): held edits of rows whose page is not loaded (another sheet, LRU) - the rows are read by key first, so
  // the edit goes with the current `rowVersion` and the computed-cell guard knows the row.
  const materialized = sliceForRows(
    queryClient,
    documentId,
    { tableInstanceId: slice.tableInstanceId, periodKey: slice.periodKey },
    slice.edits.map((edit) => edit.rowKey),
  );
  const cached = materialized instanceof Promise ? await materialized : materialized;
  const { send: guarded, blocked } = computedEditsOf(cached, slice.edits);
  if (blocked.length > 0) {
    markPendingRejected(
      slice.tableInstanceId,
      slice.periodKey,
      blocked.map(({ edit, message }) => ({ edit, message, scope: 'cell' as const })),
    );
  }

  const { now: edits, deferred } = splitByInFlight(slice.tableInstanceId, slice.periodKey, guarded);

  if (deferred.length > 0) deferUntilInFlightSettles(scheduleAutosave);

  if (edits.length === 0) return;

  // ⛔ `B-09`: the row version is the last one known to the cache, not the one the edit
  // was made against (`withKnownVersions`): otherwise an edit that waited for a retry would go
  // with a stale version and get `409` on its own changes.
  const versioned = withKnownVersions(edits, cachedSlice(queryClient, slice.tableInstanceId, slice.periodKey));
  const endInFlight = beginInFlight(slice.tableInstanceId, slice.periodKey, versioned);

  /** One part of a batch (PSS-17): success and failure are exactly of its rows. */
  const savePart = async (part: PendingEdit[]): Promise<PartResult> => {
    // ⚠ A snapshot of WHAT WAS SENT: while the patch is in flight, a new edit may arrive in the same slice
    // from another grid or from a restored queue — and confirming
    // "everything that was in the row" would erase a value the server has not seen.
    const sent = new Map(part.map((edit) => [cellKey(edit), edit]));

    let request: PatchCellsRequest;
    let response: PatchCellsResponse;
    try {
      // ⚠ The request is built INSIDE `try` (review L10, L3): a throw here would otherwise leave the parts-progress toast
      // "loading" forever and the edits "in flight".
      request = buildRequest(slice.tableInstanceId, slice.periodKey, part);
      response = await patchCells(documentId, request);
    } catch (error) {
      holdRejectedEdits(slice.tableInstanceId, slice.periodKey, error, part);
      // ⚠ AN-123: "data busy" with a scheduled retry is not a toast: the "waiting" state is shown by the indicator
      // (`useBusyRetryWaiting`). If the retry is NOT scheduled (`503` exhausted its attempts), this is already a failure, and its reason
      // the person must see (the partial-save toast refers to it).
      const waiting = error instanceof EcrApiError && error.isTransientBusy && isBusyRetryWaiting();
      if (!waiting) showApiError(error);

      return waiting ? 'waiting' : 'refused';
    }

    // ⛔ F58: the server has accepted the part - nothing below may turn it into a refusal (`afterSaved.ts`).
    const rowKeys = request.rows.map((row) => row.rowKey);
    afterSaved(queryClient, slice, [
      () => applyPatchLocally(queryClient, request, response),
      () => discardPendingRows(slice.tableInstanceId, slice.periodKey, part.map((edit) => edit.rowKey), sent),
      () => noteSaveSucceeded(slice.tableInstanceId, slice.periodKey),
      () => noteBusyRetryResolved(slice.tableInstanceId, slice.periodKey),
      () => refreshStaleness(queryClient, documentId, request.periodKey, rowKeys, request),
      () => refreshRequiredInputsAfterSave(queryClient, documentId, request.tableInstanceId, rowKeys, request.rows.flatMap((row) => row.cells.map((cell) => cell.columnCode))),
    ]);

    return 'saved';
  };

  try {
    // ⛔ PSS-17: above the server ceiling — in sequential parts, the same split as in the grid (`patchParts.ts`).
    await saveInParts(versioned, savePart, {
      tableInstanceId: slice.tableInstanceId,
      periodKey: slice.periodKey,
      slice: () => cachedSlice(queryClient, slice.tableInstanceId, slice.periodKey),
    });
  } finally {
    endInFlight();
  }
}

/**
 * Unsaved edits at DOCUMENT level: opening the store, saving
 * ownerless slices and the last chance before the tab closes.
 *
 * ⛔ The hook lives here, not in `DocumentPage.tsx`, for two reasons. First: the page
 * must not statically pull anything from the grid core (`RevoGrid` is 79.1% of the
 * route chunk, `D-132`), and this module does not touch the core at all — only
 * the store and `useCellPatch`. Second: exactly this composition ("document + grids")
 * must be reproduced by the `D14-12` proof, and it must reproduce it with the same
 * code as the product, not by rewriting effects in the test.
 *
 * ⛔ Leaving the page RESETS the store — the same as the previous scheme did,
 * only now in one place. Intercepting the exit and saving first (`useBlocker`,
 * the "there are unsaved changes" dialog) is step 3 of `D14-12`; this hook deliberately does not
 * invent a half-measure for it.
 */
export function useDocumentPending(documentId: number, ownerUserId?: number): void {
  const queryClient = useQueryClient();

  // ⚠ `401` reloads the page, and edits vanish together with memory:
  // there is nothing left to save them with, so we leave a trace for the login page
  // (`lostEdits.ts`), bound to the owner.
  useEffect(
    () =>
      onBeforeLoginRedirect((from) =>
        recordLostEdits(ownerUserId, from, (tableInstanceId, periodKey, edits) =>
          withKnownVersions(edits, cachedSlice(queryClient, tableInstanceId, periodKey)),
        ),
      ),
    [ownerUserId, queryClient],
  );

  useEffect(() => {
    openDocument(documentId);

    return () => {
      cancelAutosave();
      beaconed = null;
      clearBusyRetry();
      resetFailedSaves();
      resetPending();
      // ⚠ Together with the edit store — the confirmations for them too (`FR-2.16`).
      resetConfirmed();
      // ✎ D-461: and the reasons for manual values instead of formulas.
      resetOverrideReasons();
    };
  }, [documentId]);

  useEffect(
    () =>
      installOrphanSaver((slice) => {
        void saveOrphanSlice(queryClient, documentId, slice);
      }),
    [documentId, queryClient],
  );

  // ⚠ The last chance before the tab closes — also PER DOCUMENT, not per grid:
  // while each grid registered the listener separately, `beforeunload` carried the edits of only
  // the one where the cursor stood (`W-02`, second sentence). Now all slices of the
  // store go, including those whose grids were unmounted long ago by scrolling.
  useEffect(
    () =>
      registerUnloadFlush(hasPending, () => {
        // ⛔ AN-108 / S2-05: the session changed in another tab — the edits already lie in the `lostEdits` trace of their
        // owner, and sending them now would mean writing them under someone else's cookie. No beacon and no question.
        beaconed = null;
        if (isSessionClosed()) return false;

        // ⚠ `V-01`: here too without the rejected ones — otherwise the last chance to save
        // the correct edits would burn on the same rejection.
        const sendable = pendingSlices({ sendableOnly: true });

        // AN-39/L8-08: rejected (held) edits cannot be sent - we
        // ask about them with the browser's native question.
        const held = pendingCount() > sendable.reduce((sum, slice) => sum + slice.edits.length, 0);

        // ⛔ L8-08 (PARTIAL): when there are held edits we do NOT send the beacon. The question
        // "Leave page?" appears AFTER the handler; if the person presses
        // "Stay", the correct edits that went by beacon would remain in the store with the old
        // `baseVersion`, and a 409 would arrive on their own edits. So: the regular save
        // AFTER the handler (`setTimeout 0`) — it will refresh the versions; if they choose "Leave", the tab
        // closes, and the person has already seen the question.
        //
        // ⛔ AN-104 (`D1-03`): the same when a save is still IN FLIGHT. The beacon would carry
        // cells that are already flying, with the old cache version: the response to the first request
        // has not raised it yet, and a `409` on the beacon ("all or nothing") would take newer edits with it,
        // silently (`lostEdits` is written only on `401`). So — the browser's native
        // question; "Stay" — a regular save after the response.
        //
        // ⛔ `G1-03`: likewise when the beacon will NOT arrive: "data busy" (retry
        // is waiting), the last save failed by network or `5xx` (the beacon would go
        // to the same unavailable server), or the batch is larger than the
        // `keepalive` limit (64 KiB — the request fails immediately, silently).
        const requests = sendable.map((slice) =>
          buildRequest(
            slice.tableInstanceId,
            slice.periodKey,
            withKnownVersions(slice.edits, cachedSlice(queryClient, slice.tableInstanceId, slice.periodKey)),
          ),
        );
        const tooBig = beaconBytes(requests) > keepaliveRoom();

        // ⛔ F6-05: likewise when the unsaved change is in ANOTHER source (a dirty document header): it
        // asks "Leave page?" itself, and "Stay" would leave the grid edits after a beacon with a
        // stale cache version — `409` on their own edits. We ask the question ourselves, not relying
        // on someone else's handler.
        const otherUnsaved = hasUnsavedChangesExcept(GridUnsavedSourceId);

        if (held || otherUnsaved || hasInFlight() || isBusyRetryWaiting() || hasFailedSendable() || tooBig) {
          setTimeout(() => {
            flushAutosave();
          }, 0);

          return true;
        }

        for (const request of requests) sendPatchBeacon(documentId, request);
        beaconed = sendable.map((slice) => ({ ...slice }));

        return false;
      }, () => {
        // ⛔ L8-08 ("Leave"): the person answered "Leave" - the page is already going, there will be no regular collection.
        // We send a beacon with what still lies in the store, BUT with the same exceptions as before:
        //  - held (rejected) edits do not go - `sendableOnly`;
        //  - rows whose PATCH is still in flight are skipped (`splitByInFlight`): their version in the cache is old,
        //    and `409` ("all or nothing") would take the rest of the batch. The in-flight request itself is completed by the
        //    browser: `patchCells` sends it with `keepalive` (without it the page took the request along, and the edit was lost);
        //  - the session is closed (AN-108) - we send nothing (`sendPatchBeacon` checks this too);
        //  - a request that does not fit the page's `keepalive` limit (64 KiB together with what is in flight) is not sent: it
        //    would fail silently. The person has already been asked about it, and the edits stay in the tab trace (`lostEdits.ts`);
        //  - an unavailable server (`G1-03`) and "data busy" are NOT an exception: the beacon is free, and
        //    what was saved there is not committed, so there will be no duplicate.
        if (isSessionClosed()) return;

        const split = pendingSlices({ sendableOnly: true })
          .map((slice) => ({
            slice,
            now: splitByInFlight(slice.tableInstanceId, slice.periodKey, slice.edits).now,
          }))
          .filter(({ now }) => now.length > 0);

        beaconed = split
          .filter(({ slice, now }) =>
            sendPatchBeacon(
              documentId,
              buildRequest(
                slice.tableInstanceId,
                slice.periodKey,
                withKnownVersions(now, cachedSlice(queryClient, slice.tableInstanceId, slice.periodKey)),
              ),
            ),
          )
          .map(({ slice, now }) => ({ ...slice, edits: now }));
      }),
    [documentId, queryClient],
  );

  // ⛔ fx-e2e-grid-unload-leave: nobody sees the answer to a request that outlives the page - a refusal (`409`, `422`,
  // network) would be a silent loss. So whatever is still unconfirmed at `pagehide` leaves a trace in the tab
  // (`sessionStorage`); the next open of the document in this tab compares it with the server and offers only what
  // did not arrive. A session closed in another tab has already left its own trace (AN-108).
  useEffect(() => {
    const onPageHide = (): void => {
      if (isSessionClosed()) return;
      recordUnconfirmedEdits(ownerUserId, window.location.pathname + window.location.search, (tableInstanceId, periodKey, edits) =>
        withKnownVersions(edits, cachedSlice(queryClient, tableInstanceId, periodKey)),
      );
    };
    window.addEventListener('pagehide', onPageHide);

    return () => window.removeEventListener('pagehide', onPageHide);
  }, [ownerUserId, queryClient]);

  // ⛔ bfcache: `pagehide` (and the beacon) can happen before a page is sent to bfcache, not to its death.
  // "Back" restores the same page: edits that already went by beacon are in the store with the old
  // version, and the next save would give `409` on their own edits. So on `pageshow` with `persisted`:
  //  1) we remove from the store ONLY what went and has not changed (a cell with the same value) -
  //     edits made after the beacon (a different value) stay and go by the regular collection;
  //  2) we invalidate the slices - the grid will re-read the values and new row versions from the server.
  // Held (rejected) edits did not go by beacon - we do not touch them.
  useEffect(() => {
    const onPageShow = (event: PageTransitionEvent): void => {
      if (!event.persisted) return;
      // The same page is back with its edits in memory: the trace would offer them a second time.
      undoLeaveTrace();
      restoreAfterBfcache(queryClient);
    };
    window.addEventListener('pageshow', onPageShow);

    return () => window.removeEventListener('pageshow', onPageShow);
  }, [queryClient]);
}

/** What went by beacon last time (for restoring from bfcache); `null` - nothing. */
let beaconed: readonly PendingSliceLike[] | null = null;

interface PendingSliceLike {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edits: readonly PendingEdit[];
}

function sameSentValue(a: PendingEdit, b: PendingEdit): boolean {
  return a.isEmpty === b.isEmpty && JSON.stringify(a.value) === JSON.stringify(b.value);
}

/** Restoring a page from bfcache: see the comment in `useDocumentPending`. Exported - for tests. */
export function restoreAfterBfcache(queryClient: QueryClient): void {
  const sent = beaconed;
  beaconed = null;
  if (sent === null) return;

  for (const slice of sent) {
    const next = new Map(pendingSlice(slice.tableInstanceId, slice.periodKey));
    for (const edit of slice.edits) {
      const current = next.get(cellKey(edit));
      if (current !== undefined && sameSentValue(current, edit)) next.delete(cellKey(edit));
    }
    replacePendingSlice(slice.tableInstanceId, slice.periodKey, next);
    void queryClient.invalidateQueries({ queryKey: queryKeys.slices.one(slice.tableInstanceId, slice.periodKey) });
  }
}

/** Sum of beacon bodies in UTF-8 bytes — the way the `keepalive` limit counts them. */
function beaconBytes(requests: readonly unknown[]): number {
  return requests.reduce<number>((sum, request) => sum + bodyBytes(JSON.stringify(request)), 0);
}

/**
 * The table's loaded rows from the cache — without a request; `undefined` if it has not been read yet. ✎ Paging: frame + loaded
 * pages (`loadedSliceOf`); a row that is not loaded is absent, as before the slice arrived (synchronous paths: beacon, lost edits).
 */
function cachedSlice(
  queryClient: QueryClient,
  tableInstanceId: number,
  periodKey: number,
): TableSliceDto | undefined {
  return loadedSliceOf(queryClient, { tableInstanceId, periodKey });
}
