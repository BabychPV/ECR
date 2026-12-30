import { refreshRequiredInputsAfterSave } from './requiredInputsServer';
import { useEffect } from 'react';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { showApiError } from '@/shared/ui/notify';
import { hasUnsavedChangesExcept } from '@/shared/ui/unsavedSources';
import { EcrApiError, isSessionClosed, onBeforeLoginRedirect } from '@/api/client';
import { recordLostEdits, recordUnconfirmedEdits, undoLeaveTrace } from './lostEdits';
import { resetConfirmed } from './confirmedEdits';
import { resetOverrideReasons } from './overrideReasons';
import {
  cellKey,
  discardPendingRows,
  hasPending,
  markPendingRejected,
  openDocument,
  pendingCount,
  pendingSlice,
  pendingSlices,
  replacePendingSlice,
  resetPending,
  hasFailedSendable,
  noteSaveSucceeded,
  resetFailedSaves,
} from './pendingStore';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellsRequest, PatchCellsResponse, TableSliceDto } from '@/api/types';
import { afterSaved } from './afterSaved';
import { withKnownVersions } from './knownVersions';
import { loadedSliceOf, sliceForRows } from './paging/pagedRows';
import { computedEditsOf } from './saveErrors';
import { isTypedBeforeMove } from '@/shared/polling/movingReads';
import { beginInFlight, deferUntilInFlightSettles, hasInFlight, splitByInFlight } from './inFlightEdits';
import { saveInParts, type PartResult } from './saveInParts';
import {
  applyPatchLocally,
  bodyBytes,
  refreshStaleness,
  buildRequest,
  byVersion,
  keepaliveRoom,
  patchCells,
  sendPatchBeacon,
  type PendingEdit,
} from './cellPatchRequest';
import {
  type PendingSlice,
  installOrphanSaver,
  scheduleAutosave,
  cancelAutosave,
  flushAutosave,
  isBusyRetryWaiting,
  clearBusyRetry,
  noteBusyRetryResolved,
  holdRejectedEdits,
  GridUnsavedSourceId,
} from './autosave';

/**
 * Unsaved edits at DOCUMENT level: the hook, the saver of ownerless slices and the last chance before the tab closes.
 *
 * ⚠ Apart from `autosave.ts` for weight only: this and the trace (`lostEdits.ts`) are needed by `DocumentPendingHost`, which the
 * page loads beside the grid, while every lazy piece of the grid carries what the grid's own chunk imports (the 185 KB budget).
 */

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
    markPendingRejected(slice.tableInstanceId, slice.periodKey, blocked);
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
        const sendable = beaconable(queryClient);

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

        const split = beaconable(queryClient)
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

/** What may leave with the page: nothing the server refused, and nothing typed under the titles from before a move (F381). */
function beaconable(queryClient: QueryClient): PendingSlice[] {
  return pendingSlices({ sendableOnly: true }).flatMap((slice) => {
    const cached = cachedSlice(queryClient, slice.tableInstanceId, slice.periodKey);
    const typed = slice.edits.filter((edit) => !isTypedBeforeMove(cached, edit));
    // Of two versions, with no columns loaded to say which is shown: none leaves unseen, the browser asks.
    const edits = byVersion(typed).others.length > 0 ? [] : typed;

    return edits.length === 0 ? [] : [{ ...slice, edits }];
  });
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
