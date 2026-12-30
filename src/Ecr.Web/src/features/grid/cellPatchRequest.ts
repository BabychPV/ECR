import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, isSessionClosed, sessionUserHeaders } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { readAnewIfChanged, refuseWhileMoving } from '@/shared/polling/movingReads';
import type { PatchCell, PatchCellsRequest, PatchCellsResponse, TableSliceDto } from '@/api/types';
import { updatePagesWithRows } from './paging/pagedRows';
import { noteOwnEdits } from './paging/ownEdits';
import { applyPatchToSlice } from './sliceApply';
import { hasConfirmed } from './confirmedEdits';
import { tellRowsLeftOut } from './gridPieces';
import { recordOutOfWindow } from './outOfWindowMarks';
import { overrideReasonOf } from './overrideReasons';
import { calculationResultsKey } from '@/features/methodologies/calculationResultsKey';
import { whenRefreshIssues } from '@/features/calculationIssues/refreshIssuesPiece';
import { namedJobs } from '@/features/documents/calcStatus/calcStatusModel';
import { noteDocumentChanged, noteSavedCells } from '@/features/documents/issues/savedEdits';

/*
 * ⚠ Cell patch request and its application to the cache - a module separate from `useCellPatch.ts` (`D-132`).
 * Document-level autosave (`autosave.ts`) needs them, i.e. the static graph of the document page;
 * the grid hook, recalculation tracking and conflict labels are grid code that lives in its lazy chunk.
 * `useCellPatch.ts` re-exports everything from here: existing imports and tests do not change.
 */

/** Accumulated change of a single cell. */
export interface PendingEdit {
  rowKey: string;
  columnCode: string;
  /** Value; `null` - clear the cell (R-B4). */
  value: unknown;
  /** Explicit emptiness: the user deliberately left the cell empty. */
  isEmpty: boolean;
  /** Row version at read time; `null` - row creation (R-B2). */
  baseVersion: string | null;
  /**
   * Cell value the person SAW when entering (`null` - empty);
   * `undefined` - unknown (path without a snapshot). `withKnownVersions` uses it to recognize someone else's edit of the
   * same cell (L8-20), and it goes to the server as `expected`: a cell kept in another month's row is protected by this
   * value only. RAW, as the slice gave it: a displayed (rounded) one would be a false conflict.
   */
  before?: unknown;
  /**
   * The values divided between permits that the person saw in the cell (A, B, …), where the table shows them. Clearing the cell
   * removes them, so they go to the server as `expectedParts`; unset - none were on screen, and the server names the stored ones.
   */
  beforeParts?: readonly (string | null)[];
  /**
   * `G1-06`: text column value - compare VERBATIM (`0012` ≠ `12`).
   * Client-only, not sent to the server; if absent - rule by value.
   */
  text?: boolean;
  /**
   * F381: version of the template whose titles the person saw when typing (`templateVersionId` of the slice). ⛔ It is changed only by the
   * person's own «save again» (`editsToSaveAgain`): after a move the same column code may mean something else.
   */
  shownVersion?: number | null | undefined;
}

/** F381: the version these edits were typed under - of the first that has one; an edit without it goes with any. */
export function shownVersionOf(edits: readonly PendingEdit[]): number | undefined {
  return edits.find((edit) => edit.shownVersion != null)?.shownVersion ?? undefined;
}

/** F381: the edits of the first version, and those typed under others: these need a request of their own. */
export function byVersion(edits: readonly PendingEdit[]): { readonly first: PendingEdit[]; readonly others: PendingEdit[] } {
  const version = shownVersionOf(edits);
  const isFirst = (edit: PendingEdit): boolean => edit.shownVersion == null || edit.shownVersion === version;

  return { first: edits.filter(isFirst), others: edits.filter((edit) => !isFirst(edit)) };
}

/**
 * Assembles accumulated changes into a single request.
 *
 * ⚠ **Only changed** cells are sent. A full 500×60 slice on every
 * save is thirty thousand cells instead of three, and it does not
 * fit the 300 ms budget per hundred.
 *
 * ⚠ Three different operations (R-B4) are distinguished explicitly: a value - write,
 * `value: null` - clear, `isEmpty: true` - explicit emptiness. These are different intents,
 * and merging them into one would lose the difference between "zero here", "not yet
 * filled in here" and "deliberately empty here".
 */
export function buildRequest(
  tableInstanceId: number,
  periodKey: number,
  edits: readonly PendingEdit[],
  origin = 'UserEdit',
): PatchCellsRequest {
  const rows = new Map<string, { baseVersion: string | null; cells: PatchCell[] }>();
  // ⛔ F381: the edits of one request were typed under one version (`saveInParts` and the beacon see to it).
  const templateVersionId = shownVersionOf(edits);

  for (const edit of edits) {
    const row = rows.get(edit.rowKey) ?? { baseVersion: edit.baseVersion, cells: [] };

    // ⚠ `value` is ALWAYS present, even for explicit emptiness. The contract
    // distinguishes the three intents by the `isEmpty` flag, not by field presence: the cell
    // itself goes into the request only when it is changed, and "no field"
    // would mean "do not touch" - i.e. an empty intent in the change list.
    // ✎ D-461: reason for a manual value instead of a formula - from the dialog (`overrideReasons.ts`), for a VALUE only:
    // deleting in a manual cell returns the formula without a reason.
    const value = edit.isEmpty ? null : edit.value;
    const overrideReason =
      value === null || value === undefined ? undefined : overrideReasonOf(tableInstanceId, periodKey, edit);

    row.cells.push({
      columnCode: edit.columnCode,
      value,
      isEmpty: edit.isEmpty,
      ...(overrideReason === undefined ? {} : { overrideReason }),
      ...(edit.before === undefined ? {} : { expected: { value: edit.before } }),
      ...(value === null || value === undefined ? { expectedParts: [...(edit.beforeParts ?? [])] } : {}),
    });

    rows.set(edit.rowKey, row);
  }

  return {
    tableInstanceId,
    periodKey,
    origin,
    ...(templateVersionId === undefined ? {} : { templateVersionId }),
    // ⛔ `FR-2.16`: the server rejects a batch with an `AllowWithConfirmation` cell
    // without this flag. Set ONLY when the batch contains an edit the person
    // actually confirmed (`confirmedEdits.ts`) - and here, not in each
    // caller: three paths build the request, and none may forget it.
    ...(hasConfirmed(tableInstanceId, periodKey, edits) ? { confirmed: true } : {}),
    rows: [...rows].map(([rowKey, row]) => ({
      rowKey,
      baseVersion: row.baseVersion,
      cells: row.cells,
    })),
  };
}

/**
 * How many bytes of `keepalive` bodies the page may have in flight (`G1-03`).
 *
 * ⛔ The Fetch specification limits the SUM of `keepalive` request bodies in flight to 64 KiB for the whole page;
 * a request over it fails at once with a network error. The limit is with a margin; what does not fit goes
 * as an ordinary request, and closing the tab asks the browser's native question.
 */
export const BeaconBudgetBytes = 60 * 1024;

/** Bytes of `keepalive` bodies in flight now: autosave requests and tab-close beacons share one limit. */
let keepaliveBytes = 0;

/** Body size in UTF-8 bytes - the way the browser counts the `keepalive` limit. */
export function bodyBytes(body: string): number {
  return new TextEncoder().encode(body).length;
}

/** How many more bytes of `keepalive` bodies the browser will take now. */
export function keepaliveRoom(): number {
  return BeaconBudgetBytes - keepaliveBytes;
}

/** Takes room for a body until its request ends; `null` - it does not fit. */
function takeKeepalive(body: string): (() => void) | null {
  const size = bodyBytes(body);
  if (size > keepaliveRoom()) return null;

  keepaliveBytes += size;

  return () => {
    keepaliveBytes -= size;
  };
}

/**
 * Sends the batch of edits and returns the server response.
 *
 * ⚠ The address carries the DOCUMENT, not just the table instance: the contract route is
 * `PATCH /api/v1/documents/{documentId}/cells`. Before the audit the client hit
 * `/api/v1/cells`, which does not exist, and saving did not work at all
 * (`A7-03`).
 *
 * ⛔ A separate function, not the hook body, precisely because sending must also happen
 * FROM places where there is no hook: a slice whose grid has already been unmounted by a sheet switch
 * is saved by the document level (`autosave.ts`, `D14-12`). While this `fetch` lived
 * inside `useCellPatch`, "only a mounted grid can save" was not
 * a decision but a consequence of where the code was located.
 */
export async function patchCells(
  documentId: number,
  request: PatchCellsRequest,
): Promise<PatchCellsResponse> {
  // F380: not while the page still shows the structure from before a move of the project.
  refuseWhileMoving(documentId);
  const body = JSON.stringify(request);

  // ⛔ fx-e2e-grid-unload-leave: without `keepalive` the browser cuts the request off together with the page, and
  // the leave beacon skips rows in flight - so an edit in flight at the moment of leaving was lost without a word.
  // A body that does not fit the page's limit goes as an ordinary request: closing the tab asks while it flies.
  const release = takeKeepalive(body);

  try {
    return await apiFetch<PatchCellsResponse>(`/api/v1/documents/${documentId}/cells`, {
      method: 'PATCH',
      body,
      ...(release === null ? {} : { keepalive: true }),
    });
  } catch (error) {
    readAnewIfChanged(error);
    throw error;
  } finally {
    release?.();
  }
}

/**
 * Applies the patch response to the slice cache - WITHOUT any request.
 *
 * ⛔ `CL-01`: here stood a slice `invalidateQueries` - after EVERY successful
 * save, i.e. autosave cost a `PATCH` plus the heaviest `GET`
 * in the system. And it did not achieve its goal: recalculation is asynchronous, so the
 * refetch response mostly arrived BEFORE it, with the old computed
 * values.
 *
 * ⚠ Now the response is applied locally (`sliceApply.ts`): the operator's own values,
 * new `rowVersions`, insert rounding - all of this is already in the request and
 * response, and no request is needed. Computed columns will be brought by
 * recalculation; `useRecalculationStatus` below tracks it - by
 * `recalculationJobId` from the response (`BE-05`).
 *
 * ⛔ And the tracking does NOT bring the slice `invalidateQueries` back here. Polling the job
 * and refetching the slice are different in cost: the first costs a few hundred bytes
 * once every two seconds, the second - the heaviest `GET` in the system. Invalidation on EVERY
 * poll would roll `CL-01…03` back exactly to where they were pulled from.
 *
 * ⛔ Also called for a slice whose grid is already unmounted (`D14-12`): otherwise
 * returning to the sheet would show the OLD value from the cache - saved on the
 * server but invisible, i.e. exactly the symptom the store is meant to cure.
 */
export function applyPatchLocally(
  queryClient: QueryClient,
  request: PatchCellsRequest,
  response: PatchCellsResponse,
): void {
  const at = { tableInstanceId: request.tableInstanceId, periodKey: request.periodKey };
  const frameKey = queryKeys.slices.frame(request.tableInstanceId, request.periodKey);

  // ⛔ `G1-01`: a table read that started BEFORE this `PATCH` committed (refetch after recalculation, `addRow`, "Keep mine") is
  // NOT cancelled by a cache write: its response, read from the old DB, would bring back old values and OLD row versions - the
  // value "disappears" from the screen, and the next own edit of the row gets `409`. ✎ Paging: the frame read is RESTARTED
  // (`refetchType: 'all'` cancels it silently and reads after the commit); a page read in flight is dropped by the grid's loader
  // itself (`writeCountOf` moved) and read again. In the normal case `CL-01` stays request-free.
  const racing = queryClient.getQueryState(frameKey)?.fetchStatus === 'fetching';

  // ✎ Paging (`applyPatchToPage`, DESIGN §3): every page entry holding one of the rows - the natural order, a filtered view,
  // rows read by key. Rows that are not loaded have nothing to update: they are read with the saved values when they come into view.
  // ✎ D-461: author of the manual value for the hint - from the already-read `/me` (no request).
  const author = queryClient.getQueryData<{ userName?: string | null }>(['me'])?.userName ?? null;
  const written: [TableSliceDto, TableSliceDto][] = [];
  updatePagesWithRows(queryClient, at, new Set(request.rows.map((row) => row.rowKey)), (slice) => {
    const next = applyPatchToSlice(slice, request, response, author);
    written.push([slice, next]);

    return next;
  });
  // After the pages hold the new row versions: the next edit of the row must not meet its own save (F58).
  const noted = new Set<string>();
  for (const [slice, next] of written) noteOwnEdits(queryClient, at, request, slice, next, noted);

  // ⚠ And the table is marked stale - WITHOUT a request (`refetchType: 'none'`). A judgment worth stating aloud: local
  // application does not know the computed columns, and the slices' `staleTime` is 5 min (`CL-02`), so without this line the
  // recalculation result would not appear until re-entry. This way it appears on the next grid mount (sheet switch), costing
  // no request right now. ⚠ Only the FRAME: a stale page is re-read by the loader at once when visible, i.e. a `GET` per save.
  // The frame's re-read marks every page stale itself (`frameQueryOptions`).
  void queryClient.invalidateQueries({
    queryKey: frameKey,
    exact: true,
    // F13: a row an approved month does not take comes back marked, and the sums leave it out: only the server knows which cells.
    refetchType: racing || response.leftOut != null ? 'all' : 'none',
  });

  // A manual value set or given back: the counter of a long table and an active «manual values only» follow (nobody looks - no request).
  if (request.rows.some((row) => row.cells.some((cell) => cell.isEmpty || cell.value == null || typeof cell.overrideReason === 'string'))) {
    void queryClient.invalidateQueries({ queryKey: queryKeys.slices.manual(request.tableInstanceId, request.periodKey), exact: true });
  }

  // `FR-2.16`: the "out of window" mark. Imported, not loaded here: the grid has the module anyway, and a load that failed lost the mark silently.
  recordOutOfWindow(request.tableInstanceId, request.periodKey, response.outOfWindow ?? []);

  // F13: rows added after a month was approved are not in it; the person is told. The text is loaded apart: the grid's chunk is at its limit.
  void tellRowsLeftOut(response.leftOut, request.tableInstanceId);
}

/**
 * RC15-C: after an edit is saved, the document card is re-read when the "results are stale" banner
 * is NOT yet shown (`resultsStale === false`): the server derives the flag from the input edit time, and without this the banner
 * appeared only after a page reload.
 *
 * ⛔ Only the `false` → `true` transition, not every save: `resultsStale === true` is already shown, `null`
 * (a reader with narrowed access) and a missing card mean "we don't know", no request needed. This way autosave does not
 * pay an extra card `GET` every time (`CL-01`). Methodology numbers (header badge, same key as the panel)
 * are re-read together with the card so the badge and banner do not diverge.
 */
/**
 * ✎ ux-b48-rest AC-1: the "Needs recalculation (N)" badge is a hint, not a second-level state; its refetch after the document's first edit
 * is deferred until a PAUSE in edits (trailing debounce), not sent together with PATCH/settle: a cell commit = PATCH +
 * settle (+ silent Issues check), the summary - one re-read once the person has paused.
 */
export const SummaryRefetchDelayMs = 15_000;
const summaryTimers = new Map<string, ReturnType<typeof setTimeout>>();

function scheduleSummaryRefetch(queryClient: QueryClient, periodKey: number): void {
  const key = String(periodKey);
  const pending = summaryTimers.get(key);
  if (pending !== undefined) clearTimeout(pending);
  summaryTimers.set(
    key,
    setTimeout(() => {
      summaryTimers.delete(key);
      void queryClient.refetchQueries({ queryKey: ['documents', 'summary', periodKey], type: 'active', stale: true });
    }, SummaryRefetchDelayMs),
  );
}

export function refreshStaleness(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  savedRowKeys: readonly string[] = [],
  saved?: Pick<PatchCellsRequest, 'tableInstanceId' | 'rows'>,
  /**
   * ✎ ux-b48-rest AC-1: the PATCH response carries the recalculation job, and the watcher goes straight to `…/settle`, whose response ITSELF puts
   * `calc-status` into the cache - a separate `GET calc-status` after saving is unnecessary (requests per commit: PATCH + settle [+ summary]).
   */
  settleFollows = false,
): void {
  // ✎ D-584: saved cells - Issues marks their remarks "being re-checked", the page quietly checks once more.
  if (saved !== undefined) noteSavedCells(documentId, saved.tableInstanceId, periodKey, saved.rows);
  // A change without cells (a row added or deleted, `refreshAfterDataChange`): the chip waits for its consequences the same way.
  else noteDocumentChanged(documentId);
  // ✎ DOCUX L1 (BUG-6): a row from the calculation problem list was fixed - the list is re-read immediately (strip above the grid).
  whenRefreshIssues(queryClient, documentId, (module) => module.refreshCalcIssuesAfterSave(queryClient, documentId, savedRowKeys));

  const summaryKey = ['document', documentId, periodKey] as const;
  const summary = queryClient.getQueryData<{ resultsStale?: boolean | null }>(summaryKey);
  const becameStale = summary !== undefined && summary.resultsStale === false;

  // ⛔ AN-108 / P2-01: "Needs recalculation (N)" changes only on a false → true transition of THIS document. Otherwise -
  // only the "stale" mark without a request: the summary (the list's most expensive aggregate) is re-read when the
  // list mounts. An unconditional refetch here caused `GET /documents/summary` on EVERY autosave while the menu had its number (F389).
  void queryClient.invalidateQueries({
    queryKey: ['documents', 'summary', periodKey],
    refetchType: becameStale && !settleFollows ? 'active' : 'none',
  });
  if (becameStale && settleFollows) scheduleSummaryRefetch(queryClient, periodKey);

  // ✎ DOCUX L4: calculation state chip - "Out of date", then a quiet auto-recalculation (Q2) - polling from `calc-status`.
  // ⛔ integ-issues-stale-header AC-1: the decision is by its OWN `calc-status` key, not by the card. After a run ends nobody
  // re-reads the card (`resultsStale: true` in the cache forever), so a second edit did not wake the chip: it stood "up to date" without
  // polling, did not see the edit's job, and Issues/header/"Recalculating…" stayed old until F5. A chip that is already polling
  // (job or staleness) needs no request.
  const calcStatusKey = [...summaryKey, 'calc-status'] as const;
  const calcStatus = queryClient.getQueryData<{ activeJobs?: unknown; resultsStale?: boolean | null; calculatedAt?: string | null }>(calcStatusKey);
  // ✎ integ-fx-grid-requests AC-1: a document with no run at all (`calculatedAt === null`: no methodologies) will have no edit job -
  // it does not need `GET calc-status` on every edit (together with the wait window in `calcStatusPollMs`).
  const calcStatusQuiet =
    calcStatus !== undefined &&
    calcStatus.calculatedAt !== null &&
    !(Array.isArray(calcStatus.activeJobs) && namedJobs(calcStatus.activeJobs).length > 0) &&
    calcStatus.resultsStale !== true;
  if (!settleFollows && (becameStale || calcStatusQuiet)) void queryClient.invalidateQueries({ queryKey: calcStatusKey, exact: true });
  if (!becameStale) return;

  // ✎ ux-b48-meds AC-1: the `resultsStale` false -> true transition is known to the client without a request (own input edit; the server derives
  // the flag from the edit time) - the document card is updated locally, not by `GET /documents/{id}` on the first edit.
  queryClient.setQueryData<{ resultsStale?: boolean | null }>(summaryKey, (card) => (card === undefined ? card : { ...card, resultsStale: true }));
  void queryClient.invalidateQueries({ queryKey: summaryKey, exact: true, refetchType: 'none' });
  void queryClient.invalidateQueries({ queryKey: calculationResultsKey(documentId, periodKey), exact: true });
}

/**
 * Sends the last batch of edits when the tab is closed (`B-35`, `#38`).
 *
 * ⛔ Regular `apiFetch` does not fit here: `beforeunload` does not wait for
 * `await`, the page unloads regardless of whether the response arrived or
 * not. `keepalive: true` is the only `fetch` flag the browser honors at
 * this moment: the request continues after the document is gone, provided the
 * body fits the limit (≈64 KB) - and a single slice's edit batch fits
 * with a large margin.
 *
 * ⚠ The response is deliberately IGNORED: there is nobody to handle a conflict or update row
 * versions - the tab is already closing, and the screen that would show the
 * result disappears before it does.
 *
 * ⛔ The failure is swallowed EXPLICITLY, and this is not error handling - it is an acknowledgment that
 * it has no addressee. Swallowing here is honest precisely because no other
 * options exist: there is nothing to show a banner on (the document unloads at
 * this very moment), the console disappears with the tab, and there is no separate logger or
 * telemetry in the project to carry the fact - and
 * creating one here, in a branch executed while the page is being destroyed,
 * would mean creating a second identical request that would also not make it in time.
 * The alternative - leaving the rejection without a handler - is not "doing nothing":
 * it yields `unhandledrejection`, i.e. noise nobody reads, and a risk
 * that a handler of that event (ours or someone else's) does something else during unload.
 *
 * @returns Whether the request went out; `false` - the session is closed or the page's `keepalive` limit is used up.
 */
export function sendPatchBeacon(documentId: number, request: PatchCellsRequest): boolean {
  // ⚠ Two DIFFERENT failure paths, and `try/catch` covers only the first:
  //   • a synchronous `fetch` throw (invalid URL, policy ban) -
  //     caught by the `catch` below;
  //   • promise rejection (network down, connection cut by page
  //     unload) - never reaches `catch`, because it is no longer on the stack.
  // So both safeguards are needed, not one.
  const swallow = (): void => {
    // Intentionally empty - the reason is in the function comment.
  };

  // ⛔ AN-108 / S2-05: the tab session is closed (logout or another user in a neighboring tab) - the cookie no longer
  // belongs to the owner of these edits. The beacon does not bypass `apiFetch`, so the check here is its own; edits remain in the
  // `lostEdits` trail under their owner.
  if (isSessionClosed()) return false;
  try {
    refuseWhileMoving(documentId);
  } catch {
    return false;
  }

  const body = JSON.stringify(request);
  const release = takeKeepalive(body);
  if (release === null) return false;

  try {
    fetch(`/api/v1/documents/${documentId}/cells`, {
      method: 'PATCH',
      // ⛔ AN-108 / S2-05: the beacon bypasses `apiFetch` - the tab user's id is added here; another
      // user's cookie is rejected by the server (`409 ECR-AUTH-0409`) rather than recording the edits under their name.
      headers: { 'Content-Type': 'application/json', ...sessionUserHeaders() },
      credentials: 'include',
      keepalive: true,
      body,
    })
      .catch(swallow)
      .finally(release);

    return true;
  } catch {
    swallow();
    release();

    return false;
  }
}
