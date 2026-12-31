import { useSyncExternalStore } from 'react';
import { sameColumnValue } from './cellValue';
import { resetInFlight } from './inFlightEdits';
import type { PendingEdit } from './useCellPatch';

/**
 * Unsaved edits belong to the DOCUMENT, not to the grid (`D14-12`).
 *
 * ⛔ What broke. `pending` lived in `useState` inside `DocumentGrid`, and
 * `SheetTables` mounts grids on scroll — so a sheet has N of them, each with its
 * own state, and no outside code knows about it. Three consequences, and
 * each one costs data:
 *   — switching sheets cancelled the debounce (`DocumentGrid.tsx`,
 *     `useEffect` cleanup), and an edit younger than 500 ms vanished SILENTLY (`W-02`);
 *   — `beforeunload` saw only the grid where the cursor was;
 *   — `useBlocker` on leaving the document is impossible in principle: nobody
 *     can ask "are there unsaved changes?" because no counter exists outside a component.
 *
 * ⚠ The store is a module, not a React context, for the same reason as in
 * `app/staleVersion.tsx` and `shared/i18n`: the state must outlive the unmounting
 * of the component that produced it. A context cannot do this by definition —
 * it dies together with its provider.
 *
 * ⛔ The store is bound to ONE document. The slice key
 * (`tableInstanceId:periodKey`) is unique within a document but not across
 * documents, and without an explicit `openDocument` the edits of one report would be
 * silently appended to another — the costliest kind of bug in this system.
 *
 * ⚠ What is deliberately NOT here: sending. The store keeps the intent; who sends
 * the `PATCH` and when is up to `DocumentPage` (step 2 of `D14-12`). Otherwise the store would
 * know about the network, and it could not be tested without a server.
 */

/** Slice key within a document. */
type SliceKey = string;

/** Cell key within a slice. */
type CellKey = string;

function sliceKey(tableInstanceId: number, periodKey: number): SliceKey {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

/** Cell key — the same as in `DocumentGrid` (`rowKey:columnCode`). */
export function cellKey(edit: Pick<PendingEdit, 'rowKey' | 'columnCode'>): CellKey {
  return `${edit.rowKey}:${edit.columnCode}`;
}

/** The document whose edits are currently in the store; `null` — none. */
let openDocumentId: number | null = null;

/** Edits by slice. An empty slice is not kept in the map (see `replace`). */
const slices = new Map<SliceKey, ReadonlyMap<CellKey, PendingEdit>>();

const listeners = new Set<() => void>();

/**
 * An edit the server REJECTED (`V-01`), together with the reason.
 *
 * ⛔ What broke. A rejected cell (`abc` in an `Int`, `422`) stayed in the store as
 * an ordinary unsaved edit — and autosave carried it with EVERY next
 * batch. The server does not apply partially, so it rejected the whole
 * batch: new edits of OTHER cells were not saved either and vanished after
 * a reload. One operator error stopped the whole sheet from saving.
 *
 * ⚠ Now a rejection HOLDS the edit: it stays unsaved (marker,
 * reason, "Retry save"), but autosave does not carry it. It is retried
 * only explicitly — by the button/Ctrl+S or by a new edit of THIS cell.
 *
 * ⚠ What is held is the very VALUE that was rejected (`edit`), not the cell as such:
 * if the cell already holds another value, the rejection does not apply to it (`sendableEdits`).
 */
interface PendingRejection {
  /** The edit in the form in which it was rejected. */
  readonly edit: PendingEdit;
  /** Reason — the server text as is. */
  readonly message: string;
  /**
   * `cell` — released only by a new edit of this cell (invalid value);
   * `row` — released by any new edit of the row (`ECR-CALC-0437`: another cell
   * of the row is missing, and filling it in must go TOGETHER with the rejected one).
   */
  readonly scope: 'cell' | 'row';
  /** The server refused an EMPTY value of a required column, and nothing else. */
  readonly requiredValue?: true;
  /** Typed before the document was moved to another version of the template (F381). */
  readonly former?: true;
}

/** Rejections by slice; they exist only for cells still in `slices`. */
const rejections = new Map<SliceKey, ReadonlyMap<CellKey, PendingRejection>>();

/*
 * ⚠ The empty map is ONE instance for the whole module. `useSyncExternalStore`
 * compares snapshots by reference and throws "getSnapshot should be cached" if
 * the snapshot is created every time; `new Map()` in the getter would give exactly that — endless
 * re-rendering on every slice without edits, i.e. on most of them.
 */
const Empty: ReadonlyMap<CellKey, PendingEdit> = new Map();
const EmptyRejections: ReadonlyMap<CellKey, PendingRejection> = new Map();

function notify(): void {
  for (const listener of listeners) listener();
}

/** Subscription to any store change; returns an unsubscribe function. */
export function subscribePending(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/**
 * Declares whose edits are now in the store.
 *
 * ⛔ Changing the document CLEARS what has accumulated. This is not a loss: the store lives exactly until
 * the page is left, and leaving with unsaved edits is intercepted by `useBlocker`
 * (step 3). Keeping foreign edits would mean sending them to the next document.
 *
 * ⚠ A repeated call with the same identifier does NOTHING: `DocumentPage`
 * calls this in `useEffect`, which runs twice in `StrictMode` — clearing
 * "just in case" would destroy the edits on the second pass.
 */
export function openDocument(documentId: number): void {
  if (openDocumentId === documentId) return;

  openDocumentId = documentId;
  slices.clear();
  rejections.clear();
  // ✎ fx-discard-chip: failed-save marks belong to the previous document — otherwise the exit guard
  // (`hasFailedSendable`) and the "Not saved" chip would see a foreign slice.
  resetFailedSaves();
  notify();
}

/** The document whose edits are currently in the store. For checks and tests. */
export function currentDocumentId(): number | null {
  return openDocumentId;
}

/** Edits of one slice. The reference is stable while the slice has not changed. */
export function pendingSlice(
  tableInstanceId: number,
  periodKey: number,
): ReadonlyMap<CellKey, PendingEdit> {
  return slices.get(sliceKey(tableInstanceId, periodKey)) ?? Empty;
}

/**
 * Replaces the slice's edits entirely.
 *
 * ⚠ An empty slice is REMOVED from the map, not left empty: otherwise
 * `pendingCount()` would have to walk hundreds of dead keys, and `hasPending()`
 * would answer "yes" for a document in which everything is saved.
 */
export function replacePendingSlice(
  tableInstanceId: number,
  periodKey: number,
  edits: ReadonlyMap<CellKey, PendingEdit>,
): void {
  const key = sliceKey(tableInstanceId, periodKey);
  const current = slices.get(key) ?? Empty;

  // The same map is the same event: a redundant notification re-renders all grids.
  if (current === edits) return;

  if (edits.size === 0) {
    if (!slices.has(key)) return;
    slices.delete(key);
    // ✎ fx-discard-chip: the slice became empty (saved, "Discard mine", Undo) — the failed-save mark no longer holds anything
    // and must neither show the "Not saved" chip nor stay in the exit guard for later edits.
    noteSaveSucceeded(tableInstanceId, periodKey);
  } else {
    slices.set(key, edits);
  }

  pruneRejections(key, edits);
  notify();
}

/**
 * Removes rejections that no longer hold anything: the cell was saved (it is not in
 * `edits`) or already holds ANOTHER value.
 *
 * ⚠ One place for all slice-change paths — `put`, confirmation, replacement: a rejection
 * that outlived its edit would hold the next one, which the server has not seen yet.
 */
function pruneRejections(key: SliceKey, edits: ReadonlyMap<CellKey, PendingEdit>): void {
  const current = rejections.get(key);
  if (current === undefined) return;

  const next = new Map<CellKey, PendingRejection>();
  for (const [cell, rejection] of current) {
    const edit = edits.get(cell);
    if (edit !== undefined && wasSent(rejection.edit, edit)) next.set(cell, rejection);
  }

  if (next.size === current.size) return;
  if (next.size === 0) rejections.delete(key);
  else rejections.set(key, next);
}

/** Adds or updates one edit of the slice. */
export function putPendingEdit(
  tableInstanceId: number,
  periodKey: number,
  edit: PendingEdit,
): void {
  putPendingEdits(tableInstanceId, periodKey, [edit]);
}

/**
 * Adds or updates several edits of the slice in ONE change: one copy of the slice map,
 * one notification to subscribers.
 *
 * ⛔ What broke. Excel paste (`saveThroughStore`) called `putPendingEdit`
 * in a loop, and each call copied the WHOLE slice and notified subscribers: 30,000
 * cells — ~4.5·10⁸ copied entries and 30,000 notifications in a synchronous
 * `onPaste`. The result is identical to a sequence of single calls in the same
 * order (duplicate cell — the last edit wins).
 */
export function putPendingEdits(
  tableInstanceId: number,
  periodKey: number,
  edits: readonly PendingEdit[],
): void {
  if (edits.length === 0) return;

  const key = sliceKey(tableInstanceId, periodKey);
  const next = new Map(pendingSlice(tableInstanceId, periodKey));
  const cells = new Set<CellKey>();
  const rows = new Set<string>();

  for (const edit of edits) {
    const cell = cellKey(edit);
    next.set(cell, edit);
    cells.add(cell);
    rows.add(edit.rowKey);
  }

  // ⛔ `V-01`: a new edit of THIS cell is an explicit action that releases the rejection (so even
  // the same value typed a second time will be sent again). A row-level rejection
  // (`ECR-CALC-0437`) is released by any edit of the row: that edit most likely
  // fills in what was missing. Edits only RELEASE rejections,
  // so the batch check "any edit of the batch" equals the per-edit one.
  releaseRejections(
    key,
    (cell, rejection) =>
      cells.has(cell) || (rejection.scope === 'row' && rows.has(rejection.edit.rowKey)),
  );

  replacePendingSlice(tableInstanceId, periodKey, next);
}

function releaseRejections(
  key: SliceKey,
  release: (cell: CellKey, rejection: PendingRejection) => boolean,
): void {
  const current = rejections.get(key);
  if (current === undefined) return;

  const next = new Map([...current].filter(([cell, rejection]) => !release(cell, rejection)));
  if (next.size === current.size) return;

  // ⚠ No `notify()`: the only caller (`putPendingEdits`) immediately replaces the slice,
  // and the notification will come from there — one per batch, not two.
  if (next.size === 0) rejections.delete(key);
  else rejections.set(key, next);
}

/**
 * Removes an unsaved edit of one cell — the operator returned the saved
 * value to it (`edits.revertsToSaved`). The rejection, if any, disappears
 * together with the edit (`pruneRejections`).
 */
export function discardPendingEdit(
  tableInstanceId: number,
  periodKey: number,
  cell: Pick<PendingEdit, 'rowKey' | 'columnCode'>,
): void {
  const current = pendingSlice(tableInstanceId, periodKey);
  if (!current.has(cellKey(cell))) return;

  const next = new Map(current);
  next.delete(cellKey(cell));
  replacePendingSlice(tableInstanceId, periodKey, next);
}

/**
 * Marks edits as rejected (`V-01`).
 *
 * ⚠ Only what STILL sits in the store with the same value is marked:
 * while the request was in flight the operator could have corrected the cell, and the server has
 * not seen the new value — it cannot be held as a foreign rejection.
 *
 * @returns How many edits were marked.
 */
export function markPendingRejected(
  tableInstanceId: number,
  periodKey: number,
  marks: readonly PendingRejection[],
): number {
  const key = sliceKey(tableInstanceId, periodKey);
  const edits = pendingSlice(tableInstanceId, periodKey);
  const next = new Map(rejections.get(key) ?? EmptyRejections);
  let marked = 0;

  for (const mark of marks) {
    const cell = cellKey(mark.edit);
    const edit = edits.get(cell);
    if (edit === undefined || !wasSent(mark.edit, edit)) continue;

    next.set(cell, mark);
    marked += 1;
  }

  if (marked === 0) return 0;

  rejections.set(key, next);
  notify();

  return marked;
}

/** Rejections of a slice. The reference is stable while they have not changed. */
export function pendingRejections(
  tableInstanceId: number,
  periodKey: number,
): ReadonlyMap<CellKey, PendingRejection> {
  return rejections.get(sliceKey(tableInstanceId, periodKey)) ?? EmptyRejections;
}

/** Rejections of a slice with a subscription to changes. */
export function usePendingRejections(
  tableInstanceId: number,
  periodKey: number,
): ReadonlyMap<CellKey, PendingRejection> {
  return useSyncExternalStore(
    subscribePending,
    () => pendingRejections(tableInstanceId, periodKey),
    () => EmptyRejections,
  );
}

/**
 * Edits of the slice that autosave IS ALLOWED to carry: everything except rejected
 * (`V-01`).
 *
 * ⛔ This filter is the fix: a rejected edit in a batch means a batch
 * that the server rejects entirely, no matter how many correct edits it holds.
 */
export function sendableEdits(
  tableInstanceId: number,
  periodKey: number,
  edits: readonly PendingEdit[] = [...pendingSlice(tableInstanceId, periodKey).values()],
): PendingEdit[] {
  const held = pendingRejections(tableInstanceId, periodKey);
  if (held.size === 0) return [...edits];

  return edits.filter((edit) => {
    const rejection = held.get(cellKey(edit));

    return rejection === undefined || !wasSent(rejection.edit, edit);
  });
}

/**
 * F381: all unsaved edits of the slice for the person's own «save again». An edit held because it was typed before a move goes under the
 * version shown now: the person was told to check the column first.
 *
 * ⛔ Only from Ctrl+S and the «save again» buttons. Autosave, undo and the beacon never say the new version for an edit typed under a former one.
 *
 * @param shown Version of the columns on the screen; the page not read anew yet - the former one, and the server refuses again.
 */
export function editsToSaveAgain(tableInstanceId: number, periodKey: number, shown: number | null | undefined): PendingEdit[] {
  const held = shown == null ? EmptyRejections : pendingRejections(tableInstanceId, periodKey);
  const checked = [...pendingSlice(tableInstanceId, periodKey).values()]
    .filter((edit) => held.get(cellKey(edit))?.former)
    .map((edit) => ({ ...edit, shownVersion: shown }));
  putPendingEdits(tableInstanceId, periodKey, checked);

  return [...pendingSlice(tableInstanceId, periodKey).values()];
}

/**
 * Removes the edits of the listed ROWS of the slice — the form used by
 * saving: the server answers per row, and a row must be confirmed as a whole.
 *
 * ⚠ Rows, not cells: while the patch was in flight the user could keep editing the same
 * cell, and removing "everything that was in the request" would erase an edit
 * the server has not seen.
 *
 * ✎ 2026-09-21. "The edit was changed in the meantime" was checked by object REFERENCE
 * (`keepChangedAfter.get(key) !== edit`), and that was the wrong criterion. The patch
 * is also built by paths that do not write to the store at all — paste from the clipboard,
 * undo/redo (`DocumentGrid.applyHistory`), the ownerless slice
 * (`autosave.saveOrphanSlice`): the `sent` snapshot holds NEW objects there, so
 * any store edit in the same row looked "newer" and the unsaved
 * mark was not lost, even though the server had just written the same value.
 *
 * ⛔ Now the VALUE is compared, and as a string. After `e470777a`
 * `decimal` travels as a string, so the same number legitimately exists as `5`, `'5'` and
 * `'5.0000000000'`; `!==` (like `String(a) !== String(b)`) would answer
 * "changed" for every such pair, and the mark would NEVER be cleared.
 */
export function discardPendingRows(
  tableInstanceId: number,
  periodKey: number,
  rowKeys: Iterable<string>,
  keepChangedAfter?: ReadonlyMap<CellKey, PendingEdit>,
): void {
  const current = pendingSlice(tableInstanceId, periodKey);
  if (current.size === 0) return;

  const rows = new Set(rowKeys);
  const next = new Map<CellKey, PendingEdit>();

  for (const [key, edit] of current) {
    const sent = rows.has(edit.rowKey);
    const confirmed = keepChangedAfter?.get(key);
    const newer = keepChangedAfter !== undefined && !wasSent(confirmed, edit);

    if (!sent) next.set(key, edit);
    else if (newer) next.set(key, rebased(edit, confirmed));
  }

  replacePendingSlice(tableInstanceId, periodKey, next);
}

/**
 * A newer edit of a cell whose previous value the server has just ACCEPTED: now
 * it sits on top of the accepted value, not of what the person saw at first.
 *
 * ⛔ AN-39 / L8-20: without this `withKnownVersions` would take its own just-saved
 * value for a foreign one (cache ≠ `before`) and keep the old row version -
 * `409` on its own changes (the same class as `B-09`).
 */
function rebased(edit: PendingEdit, confirmed: PendingEdit | undefined): PendingEdit {
  if (confirmed === undefined || edit.before === undefined) return edit;

  return { ...edit, before: confirmed.isEmpty ? null : confirmed.value };
}

/**
 * Whether the server has just accepted exactly THIS value.
 *
 * ⛔ It does not concern a cell that was not in the patch (`sent === undefined`) at
 * all — it stays unsaved. This is not the same as "the value differs":
 * a patch row could carry two cells out of three.
 *
 * ⚠ `isEmpty` is compared separately from the value: "deliberately empty here" and "clear
 * the cell" are different intents with the same `value: null` (`R-B4`), and reducing them
 * to one equality would confirm something other than what was sent.
 */
export function wasSent(sent: PendingEdit | undefined, edit: PendingEdit): boolean {
  if (sent === undefined) return false;

  if (sent.isEmpty !== edit.isEmpty) return false;

  // ⛔ `G1-06`: text column — verbatim: `5.0` after a sent `5` is
  // a NEWER edit, not the same number.
  return sameColumnValue(sent.text === true || edit.text === true ? 'String' : undefined, sent.value, edit.value);
}

/** How many unsaved cells there are in the WHOLE document. */
export function pendingCount(): number {
  let total = 0;
  for (const slice of slices.values()) total += slice.size;

  return total;
}

/** Whether the document has at least one unsaved edit. */
export function hasPending(): boolean {
  return slices.size > 0;
}

/**
 * Whether the document has an edit that autosave IS ALLOWED to carry (`V-01`).
 *
 * AN-28 P2-1: this is what lets save-waiting tell "a request is still in flight" from
 * "only rejection-held edits remain" - the latter cannot be awaited, however long you wait.
 */
export function hasSendablePending(): boolean {
  for (const key of slices.keys()) {
    const [tableInstanceId, periodKey] = key.split(':').map(Number) as [number, number];
    if (sendableEdits(tableInstanceId, periodKey).length > 0) return true;
  }

  return false;
}

/** A held (server-rejected) edit with its slice address. */
export interface HeldEdit {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edit: PendingEdit;
  /** Rejection reason - the server text as is. */
  readonly message: string;
}

/**
 * The first held edit of the document; `null` - none are held.
 *
 * ⚠ Only one that still sits in the store with the SAME value: if the operator
 * has already corrected the cell, the rejection does not apply to it (`sendableEdits`).
 */
export function firstHeldEdit(): HeldEdit | null {
  for (const [key, held] of rejections) {
    const edits = slices.get(key);
    if (edits === undefined) continue;

    for (const [cell, rejection] of held) {
      const edit = edits.get(cell);
      if (edit === undefined || !wasSent(rejection.edit, edit)) continue;

      const [tableInstanceId, periodKey] = key.split(':').map(Number) as [number, number];

      return { tableInstanceId, periodKey, edit, message: rejection.message };
    }
  }

  return null;
}

/** Slices that have unsaved edits — to send them all together. */
export function pendingSlices(options: { sendableOnly?: boolean } = {}): readonly {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edits: readonly PendingEdit[];
}[] {
  return [...slices]
    .map(([key, edits]) => {
      const [tableInstanceId, periodKey] = key.split(':').map(Number) as [number, number];
      const all = [...edits.values()];

      return {
        tableInstanceId,
        periodKey,
        // ⛔ `V-01`: autosave and `beforeunload` take only what a rejection does not
        // hold — see `sendableEdits`.
        edits: options.sendableOnly === true ? sendableEdits(tableInstanceId, periodKey, all) : all,
      };
    })
    .filter((slice) => slice.edits.length > 0);
}

/** Slice key for failed-save marks. */
function failedKeyOf(tableInstanceId: number, periodKey: number): string {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

/**
 * Slices whose LAST save did not arrive: network, `5xx`, a rejection without marks
 * (`G1-03`).
 *
 * ⛔ Until then the browser's "Leave the page?" question appeared only with held
 * edits or a request in flight. After a network/`5xx` failure the edits stayed
 * "eligible for sending", and closing the tab relied on the beacon — to the same
 * unavailable server, silently. Now such a slice is a reason to ask.
 */
const failedSlices = new Set<string>();
const failedListeners = new Set<() => void>();

function notifyFailed(): void {
  for (const listener of failedListeners) listener();
}

/** The slice save arrived: clears the `G1-03` mark. */
export function noteSaveSucceeded(tableInstanceId: number, periodKey: number): void {
  if (failedSlices.delete(failedKeyOf(tableInstanceId, periodKey))) notifyFailed();
}

export function noteSaveFailed(tableInstanceId: number, periodKey: number): void {
  const key = failedKeyOf(tableInstanceId, periodKey);
  if (failedSlices.has(key)) return;

  failedSlices.add(key);
  notifyFailed();
}

/** Whether the slice's last save failed (network, `5xx`) — for "Retry save" (`G1-04`). */
export function hasFailedSave(tableInstanceId: number, periodKey: number): boolean {
  return failedSlices.has(failedKeyOf(tableInstanceId, periodKey));
}

/** The same as `hasFailedSave`, as React state. */
export function useFailedSave(tableInstanceId: number, periodKey: number): boolean {
  const read = (): boolean => hasFailedSave(tableInstanceId, periodKey);

  return useSyncExternalStore(subscribeFailed, read, read);
}

function subscribeFailed(listener: () => void): () => void {
  failedListeners.add(listener);

  return () => {
    failedListeners.delete(listener);
  };
}

/** Whether there is a slice with a failed last save that still holds edits to send. */
export function hasFailedSendable(): boolean {
  for (const key of failedSlices) {
    const [tableInstanceId, periodKey] = key.split(':').map(Number) as [number, number];
    if (sendableEdits(tableInstanceId, periodKey).length > 0) return true;
  }

  return false;
}

/** Reset of the `G1-03` marks together with the edit store (leaving the document, tests). */
export function resetFailedSaves(): void {
  if (failedSlices.size === 0) return;

  failedSlices.clear();
  notifyFailed();
}

/**
 * Resets the store completely — leaving the document and tests.
 *
 * ⚠ Module state survives unmounting, so without this the next test
 * would see the edits of the previous one (the same lesson as `resetStaleVersion`).
 */
export function resetPending(): void {
  openDocumentId = null;
  slices.clear();
  rejections.clear();
  // AN-104: the "in flight" registry belongs to the same document.
  resetInFlight();
  // `G1-03`: failed-save marks belong to the same document.
  resetFailedSaves();
  notify();
}

/** Edits of a slice with a subscription to changes. */
export function usePendingSlice(
  tableInstanceId: number,
  periodKey: number,
): ReadonlyMap<CellKey, PendingEdit> {
  return useSyncExternalStore(
    subscribePending,
    () => pendingSlice(tableInstanceId, periodKey),
    () => Empty,
  );
}

/**
 * The number of unsaved edits of the document with a subscription.
 *
 * ⚠ The snapshot is a NUMBER, not an object: `useSyncExternalStore` compares by
 * reference, and any composite snapshot would have to be cached by hand. The same
 * technique and for the same reason as in `shared/i18n`.
 */
export function usePendingCount(): number {
  return useSyncExternalStore(subscribePending, pendingCount, () => 0);
}
