import { safeReturnPath } from '@/shared/safeReturnPath';
import { sameCellValue } from './cellValue';
import { inFlightEdit } from './inFlightEdits';
import { currentDocumentId, pendingCount, pendingSlices } from './pendingStore';
import type { PendingEdit } from './useCellPatch';

/**
 * Unsaved edits that died along with the session - and the EDITS themselves, not
 * only the fact of loss (`FR-3.6` "recovery after connection loss", `D14-12`).
 *
 * ⛔ What broke. On `401` the client does `window.location.assign('/login?…')`
 * (`api/client.ts`) - a full reload. Unsaved edits live only in
 * memory (`pendingStore.ts`), and there is nothing left to save them to the server with: the session
 * was rejected. They vanished SILENTLY - the person saw the login form and did not know that
 * what they had entered was gone.
 *
 * ✎ The first step stored only the FACT here (document, count, return address):
 * the login page said "N changes lost", and all the person could do was
 * enter them again. Now the values themselves are stored here, together with the slice address
 * (`tableInstanceId`, `periodKey`) and the `baseVersion` of each row, so
 * `RestoreEditsBanner` on the document can RESTORE them - and where the row version
 * has changed in the meantime, honestly show a conflict instead of a silent overwrite.
 *
 * ⛔ `sessionStorage`, not `localStorage`: the trace must disappear with the tab,
 * not wait for the next person to sit at this computer. This is not style: the trace
 * now holds the reported NUMBERS THAT WERE ENTERED, and they have no
 * right to outlive the tab.
 *
 * ⛔ The key contains the `userId` of the edits' owner. The login page reads the trace only
 * AFTER login and only for its own user - another user on a shared computer
 * will not even learn that something was lost in someone else's document, let alone
 * apply foreign values to their own document.
 *
 * ⚠ The key version is `v2` because the record shape changed incompatibly. The old (`v1`)
 * would stay in a tab where the previous bundle managed to work, and would be read
 * as "zero edits" - a banner without any edit is worse than none.
 */
const LostEditsKeyPrefix = 'ecr.lostEdits.v2:';

/** Storage key for a user's document: an unanswered trace of one document does not give way to another's. */
function lostEditsKey(userId: number, documentId: number): string {
  return `${LostEditsKeyPrefix}${String(userId)}:${String(documentId)}`;
}

/**
 * Maximum number of edits that fit into the trace of ONE document.
 *
 * ⚠ One edit in JSON is ~200 bytes, so a full trace is ~1 MB of a typical 5 MB `sessionStorage` quota. What reaches
 * the server after the page has left fits the browser's `keepalive` limit (64 KiB, some hundreds of cells), so every
 * such edit is in the trace and is compared with the server by value.
 *
 * ⛔ What does not fit is known only by number (`RestoreSlice.dropped`): it is never taken for saved, and the banner
 * says how many values were not kept. The values of the last leave go first, in input order; older unanswered ones
 * give way.
 */
export const MaxRestoredEdits = 5_000;

/** The bound when the full trace does not fit the quota (other documents hold theirs): less is better than nothing. */
const TightRestoredEdits = 500;

/** An edit in the trace; `sent` - another value of the same cell that was in flight when the page left. */
export type LostEdit = PendingEdit & { readonly sent?: unknown };

/** Edits of one slice - address plus the values themselves. */
export interface RestoreSlice {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edits: readonly LostEdit[];
  /** How many more unsaved edits of this slice did not fit into the trace. */
  readonly dropped?: number;
}

/** Substitutes the last known row versions into the slice's edits (see `withKnownVersions`). */
export type RefreshVersions = (
  tableInstanceId: number,
  periodKey: number,
  edits: readonly PendingEdit[],
) => readonly PendingEdit[];

/** What was lost. */
export interface LostEdits {
  readonly documentId: number;
  /** How many edits were ACTUALLY unsaved (may be greater than those that fit). */
  readonly count: number;
  /** Where the user was redirected to login from - to bring the person back to the document. */
  readonly from: string;
  /** Edits that fit into the trace - at most `MaxRestoredEdits`. */
  readonly slices: readonly RestoreSlice[];
  /**
   * The page left without seeing the answer to its last requests: some of these edits may already be on the server.
   * The document compares them with the server before offering anything (`RestoreEditsBanner`).
   */
  readonly unconfirmed?: boolean;
}

/** How many edits can actually be restored (those that fit into the trace). */
export function restorableCount(lost: LostEdits): number {
  let total = 0;
  for (const slice of lost.slices) total += slice.edits.length;

  return total;
}

/** How many edits the slices stand for - together with those that did not fit. */
export function unsavedCount(slices: readonly RestoreSlice[]): number {
  return slices.reduce((sum, slice) => sum + slice.edits.length + (slice.dropped ?? 0), 0);
}

function storage(): Storage | null {
  try {
    return typeof window === 'undefined' ? null : window.sessionStorage;
  } catch {
    // Private mode / blocked site data: there will be no trace, but no crash either.
    return null;
  }
}

/** Trims the document's edits to `bound`; what did not fit stays as a number, by slice. */
function capSlices(slices: readonly RestoreSlice[], bound: number): RestoreSlice[] {
  let left = bound;

  return slices.map((slice) => {
    const edits = slice.edits.slice(0, left);
    left -= edits.length;
    const dropped = (slice.dropped ?? 0) + slice.edits.length - edits.length;

    return {
      tableInstanceId: slice.tableInstanceId,
      periodKey: slice.periodKey,
      edits,
      ...(dropped === 0 ? {} : { dropped }),
    };
  });
}

/** Merges a new trace with an unanswered one, by cell: the newest value wins and goes first. */
function mergeSlices(newest: readonly RestoreSlice[], unanswered: readonly RestoreSlice[]): RestoreSlice[] {
  const merged = new Map(newest.map((slice) => [`${String(slice.tableInstanceId)}:${String(slice.periodKey)}`, slice]));

  for (const old of unanswered) {
    const key = `${String(old.tableInstanceId)}:${String(old.periodKey)}`;
    const fresh = merged.get(key);
    if (fresh === undefined) {
      merged.set(key, old);
      continue;
    }

    const cells = new Set(fresh.edits.map((edit) => `${edit.rowKey}:${edit.columnCode}`));
    const rest = old.edits.filter((edit) => !cells.has(`${edit.rowKey}:${edit.columnCode}`));
    // The same edits written twice (`401`, then `pagehide`): what did not fit the first time is in `fresh` already.
    const dropped = old.dropped ?? 0;
    const repeated = rest.length === 0 && dropped <= fresh.edits.length - old.edits.length;
    merged.set(key, { ...fresh, edits: [...fresh.edits, ...rest], dropped: repeated ? 0 : dropped });
  }

  return [...merged.values()];
}

/**
 * Writes the trace if there is something to lose. Called before redirecting to login.
 *
 * ⚠ Owner unknown (profile not loaded yet) - we write NOTHING: a trace
 * without an owner would be shown to anyone, and would now also let foreign
 * numbers be applied.
 */
export function recordLostEdits(
  ownerUserId: number | undefined,
  from: string,
  refreshVersions?: RefreshVersions,
): void {
  writeTrace(ownerUserId, from, refreshVersions, false);
}

/** What the last `pagehide` replaced: `pageshow` of the same page puts it back (`undoLeaveTrace`). */
let beforeLeave: { readonly key: string; readonly raw: string | null } | null = null;

/** Leaves a trace of edits whose saving was not confirmed when the page left (tab closed, reload, another address). */
export function recordUnconfirmedEdits(
  ownerUserId: number | undefined,
  from: string,
  refreshVersions?: RefreshVersions,
): void {
  const documentId = currentDocumentId();
  if (ownerUserId === undefined || documentId === null) return;

  const key = lostEditsKey(ownerUserId, documentId);
  beforeLeave = { key, raw: storage()?.getItem(key) ?? null };
  writeTrace(ownerUserId, from, refreshVersions, true);
}

/** The same page came back from bfcache with its edits in memory: only what `pagehide` wrote is taken back. */
export function undoLeaveTrace(): void {
  if (beforeLeave === null) return;

  if (beforeLeave.raw === null) storage()?.removeItem(beforeLeave.key);
  else storage()?.setItem(beforeLeave.key, beforeLeave.raw);
  beforeLeave = null;
}

function writeTrace(
  ownerUserId: number | undefined,
  from: string,
  refreshVersions: RefreshVersions | undefined,
  unconfirmed: boolean,
): void {
  const documentId = currentDocumentId();
  if (ownerUserId === undefined || documentId === null || pendingCount() === 0) return;

  // ⛔ G1-08: `baseVersion` in storage is the version at the moment of INPUT (`captureEdit`); only sending
  // pulls it up to the last known (`withKnownVersions`), and on `401`
  // there is no sending. Without this, an edit made on top of the person's OWN successful
  // save of the same row (the cache already at `v2`, the edit still `v1`), after login
  // would look like "someone else's change to the row" - `planRestore` would reject the person's own edits
  // as a conflict. So we store the versions with which autosave would have sent them
  // at this very moment.
  const slices = pendingSlices().map((slice) => ({
    tableInstanceId: slice.tableInstanceId,
    periodKey: slice.periodKey,
    edits: (refreshVersions?.(slice.tableInstanceId, slice.periodKey, slice.edits) ?? slice.edits).map((edit): LostEdit => {
      // ⛔ Typed over a value still in flight: if that value lands, the cell holds the person's OWN save, not a conflict.
      const flying = inFlightEdit(slice.tableInstanceId, slice.periodKey, edit);
      const sent = flying === undefined || flying.isEmpty ? null : flying.value;

      return flying === undefined || sameCellValue(sent, edit.value) ? edit : { ...edit, sent };
    }),
  }));

  // ⛔ An unanswered trace is not replaced: the person has not restored or dismissed those edits yet.
  const unanswered = peekLostEdits(ownerUserId, documentId);

  saveTrace(ownerUserId, {
    documentId,
    from,
    slices: mergeSlices(slices, unanswered?.slices ?? []),
    // Edits KNOWN to be lost (`401`) stay so: `pagehide` fires right after the redirect to login with the same edits.
    ...(unconfirmed && (unanswered === null || unanswered.unconfirmed === true) ? { unconfirmed } : {}),
  });
}

/** Writes the trace; `false` - not written even with the tight bound, and what was written earlier stays. */
function saveTrace(userId: number, value: Omit<LostEdits, 'count'>): boolean {
  for (const bound of [MaxRestoredEdits, TightRestoredEdits]) {
    const slices = capSlices(value.slices, bound);
    try {
      storage()?.setItem(
        lostEditsKey(userId, value.documentId),
        JSON.stringify({ ...value, slices, count: unsavedCount(slices) }),
      );

      return true;
    } catch {
      // An overflowing storage is no reason to break the redirect.
    }
  }

  return false;
}

/**
 * Takes over the trace of the previous client: one per user, under a key without the document.
 *
 * ⛔ It is written exactly during an update: the server is down, an edit fails in an open tab, then the old client
 * goes to the login page, and the new client is loaded there. Unread, the edit would be lost silently.
 *
 * ✎ 2026-12-22: remove in the second release after this one: the trace lives no longer than its tab, so by then
 * no open tab has been written to by the client without the document in the key.
 */
function adoptOldTrace(userId: number): void {
  const oldKey = `${LostEditsKeyPrefix}${String(userId)}`;
  const old = parseTrace(storage()?.getItem(oldKey) ?? null);
  if (old === null) return;

  // The old client counted what did not fit for the whole document.
  const dropped = old.count - unsavedCount(old.slices);
  const slices = old.slices.map((slice, index) => (index === 0 && dropped > 0 ? { ...slice, dropped } : slice));
  const own = parseTrace(storage()?.getItem(lostEditsKey(userId, old.documentId)) ?? null);

  if (saveTrace(userId, { ...old, slices: mergeSlices(own?.slices ?? [], slices) })) storage()?.removeItem(oldKey);
}

/** Leaves in the trace only the edits still without an answer; none - the trace is erased. */
export function keepLostEdits(userId: number, lost: LostEdits, unanswered: readonly RestoreSlice[]): void {
  if (unanswered.length === 0) clearLostEdits(userId, lost.documentId);
  else saveTrace(userId, { ...lost, slices: unanswered });
}

/** Whether the tab holds at least one trace (without reading others' content). */
export function anyLostEdits(): boolean {
  const store = storage();
  if (store === null) return false;

  for (let i = 0; i < store.length; i++) {
    if (store.key(i)?.startsWith(LostEditsKeyPrefix) === true) return true;
  }

  return false;
}

/**
 * Reads the user's trace WITHOUT erasing it.
 *
 * ⛔ Reading without erasing, and this is not minor. While the trace carried only a fact,
 * showing it once was enough - nothing else was done with it. Now
 * the trace is the data itself, and between the login page and the document it must
 * SURVIVE: erasing at login would destroy the edits exactly when the person
 * agreed to restore them. It is erased by whoever disposed of the edits -
 * `clearLostEdits` (applied, rejected).
 *
 * @param documentId The trace of this document; without it - any, edits known to be lost (`401`) first.
 */
export function peekLostEdits(userId: number, documentId?: number): LostEdits | null {
  const store = storage();
  if (store === null) return null;

  adoptOldTrace(userId);
  if (documentId !== undefined) return parseTrace(store.getItem(lostEditsKey(userId, documentId)));

  const prefix = `${LostEditsKeyPrefix}${String(userId)}:`;
  const traces: LostEdits[] = [];
  for (let i = 0; i < store.length; i++) {
    const key = store.key(i);
    const trace = key?.startsWith(prefix) === true ? parseTrace(store.getItem(key)) : null;
    if (trace !== null) traces.push(trace);
  }

  return traces.find((trace) => trace.unconfirmed !== true) ?? traces[0] ?? null;
}

function parseTrace(raw: string | null): LostEdits | null {
  if (raw === null) return null;

  try {
    const value = JSON.parse(raw) as Partial<LostEdits>;
    if (typeof value.documentId !== 'number' || typeof value.count !== 'number') return null;

    return {
      documentId: value.documentId,
      count: value.count,
      // ⛔ One check of the return address for the whole app - the same one as
      // for `?from=` on the login page: a private copy here let `/\evil` through
      // and control characters that `safeReturnPath` cuts off.
      from: safeReturnPath(typeof value.from === 'string' ? value.from : null),
      slices: parseSlices(value.slices),
      ...(value.unconfirmed === true ? { unconfirmed: true } : {}),
    };
  } catch {
    return null;
  }
}

/** Erases the user's trace of the document: edits applied or deliberately rejected. */
export function clearLostEdits(userId: number, documentId: number): void {
  storage()?.removeItem(lostEditsKey(userId, documentId));
}

/**
 * Parsing of stored edits.
 *
 * ⛔ EVERY field is checked, not just the presence of an array. The content of
 * `sessionStorage` is a string that survived a page reload and could
 * have been written by another bundle or edited by hand; an edit with a `rowKey`
 * of type `object` would travel from here all the way to the `PATCH` body, and the server would refuse
 * with something unexpected instead of us simply not taking it.
 */
function parseSlices(raw: unknown): RestoreSlice[] {
  if (!Array.isArray(raw)) return [];

  const slices: RestoreSlice[] = [];

  for (const item of raw as readonly Partial<RestoreSlice>[]) {
    if (typeof item?.tableInstanceId !== 'number' || typeof item.periodKey !== 'number') continue;
    if (!Array.isArray(item.edits)) continue;

    const edits = (item.edits as readonly unknown[]).filter(isEdit);
    const dropped = typeof item.dropped === 'number' && item.dropped > 0 ? item.dropped : 0;
    if (edits.length === 0 && dropped === 0) continue;

    slices.push({
      tableInstanceId: item.tableInstanceId,
      periodKey: item.periodKey,
      edits,
      ...(dropped === 0 ? {} : { dropped }),
    });
  }

  return slices;
}

function isEdit(value: unknown): value is LostEdit {
  if (typeof value !== 'object' || value === null) return false;

  const edit = value as Partial<PendingEdit>;

  return (
    typeof edit.rowKey === 'string' &&
    typeof edit.columnCode === 'string' &&
    typeof edit.isEmpty === 'boolean' &&
    (edit.baseVersion === null || typeof edit.baseVersion === 'string') &&
    // ⚠ Exactly the presence of the KEY, not the truthiness of the value: `null` means "clear
    // the cell" (`R-B4`), a legitimate intent, while a missing field would go into the `PATCH`
    // as "leave the cell alone" inside the change list.
    'value' in edit
  );
}
