import { safeReturnPath } from '@/shared/safeReturnPath';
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

/** Storage key for a user. */
function lostEditsKey(userId: number): string {
  return `${LostEditsKeyPrefix}${String(userId)}`;
}

/**
 * Maximum number of edits that fit into the trace.
 *
 * ⚠ The number is named, not "however many fit", and here is where it came from. One
 * edit in JSON is ~110 bytes (`rowKey` - a GUID in `N` format, `baseVersion` -
 * base64 of eight bytes), so 500 edits ≈ 55 KB with a typical
 * `sessionStorage` quota of 5 MB per origin. The margin is twofold even if the tab
 * holds traces of several users and the rest of our keys.
 *
 * ⛔ The limit is on EDITS, not bytes: `setItem` throws `QuotaExceededError`
 * only after we have collected and serialized the whole trace, and catching the quota
 * would mean leaving the person without a trace at all (the `catch` branch below). The real
 * volume of unsaved data within 500 ms of quiet is a few cells; hundreds occur only
 * after pasting from Excel, and 500 covers a 100×5 paste.
 *
 * ⚠ What happens on overflow. The trace carries the FIRST 500 edits (storage order is
 * input order), while `count` stays the FULL number of unsaved edits, so the
 * banner says "restored X of Y" and does not pretend that exactly as many were lost
 * as fit. The difference must not be silently cut off: that is the same silent
 * loss this whole module exists against.
 */
const MaxRestoredEdits = 500;

/** Edits of one slice - address plus the values themselves. */
export interface RestoreSlice {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edits: readonly PendingEdit[];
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
  /** Edits that could be saved - at most `MaxRestoredEdits`. */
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

function storage(): Storage | null {
  try {
    return typeof window === 'undefined' ? null : window.sessionStorage;
  } catch {
    // Private mode / blocked site data: there will be no trace, but no crash either.
    return null;
  }
}

/**
 * Trims the document's edits to `MaxRestoredEdits` without breaking slices.
 *
 * ⚠ A slice that did not fit WHOLE is trimmed by cells rather than
 * discarded: half a table is better than none, and what exactly did not fit
 * is visible from the difference between `count` and `restorableCount`.
 */
function capSlices(slices: readonly RestoreSlice[]): RestoreSlice[] {
  const capped: RestoreSlice[] = [];
  let left = MaxRestoredEdits;

  for (const slice of slices) {
    if (left <= 0) break;

    const edits = slice.edits.slice(0, left);
    left -= edits.length;

    capped.push({
      tableInstanceId: slice.tableInstanceId,
      periodKey: slice.periodKey,
      edits,
    });
  }

  return capped;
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

/**
 * Leaves a trace of edits whose saving was not confirmed when the page left (tab closed, reload, another address).
 *
 * ⚠ A trace of edits KNOWN to be lost (`401`) is not overwritten: the person has not decided on it yet, and on a
 * redirect to login `pagehide` fires right after it with the same edits.
 */
export function recordUnconfirmedEdits(
  ownerUserId: number | undefined,
  from: string,
  refreshVersions?: RefreshVersions,
): void {
  if (ownerUserId === undefined) return;

  const existing = peekLostEdits(ownerUserId);
  if (existing !== null && existing.unconfirmed !== true) return;

  writeTrace(ownerUserId, from, refreshVersions, true);
}

function writeTrace(
  ownerUserId: number | undefined,
  from: string,
  refreshVersions: RefreshVersions | undefined,
  unconfirmed: boolean,
): void {
  const documentId = currentDocumentId();
  const count = pendingCount();
  if (ownerUserId === undefined || documentId === null || count === 0) return;

  // ⛔ G1-08: `baseVersion` in storage is the version at the moment of INPUT (`captureEdit`); only sending
  // pulls it up to the last known (`withKnownVersions`), and on `401`
  // there is no sending. Without this, an edit made on top of the person's OWN successful
  // save of the same row (the cache already at `v2`, the edit still `v1`), after login
  // would look like "someone else's change to the row" - `planRestore` would reject the person's own edits
  // as a conflict. So we store the versions with which autosave would have sent them
  // at this very moment.
  const slices =
    refreshVersions === undefined
      ? pendingSlices()
      : pendingSlices().map((slice) => ({
          ...slice,
          edits: refreshVersions(slice.tableInstanceId, slice.periodKey, slice.edits),
        }));

  const value: LostEdits = {
    documentId,
    count,
    from,
    slices: capSlices(slices),
    ...(unconfirmed ? { unconfirmed } : {}),
  };
  try {
    storage()?.setItem(lostEditsKey(ownerUserId), JSON.stringify(value));
  } catch {
    // An overflowing storage is no reason to break the redirect.
  }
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
 */
export function peekLostEdits(userId: number): LostEdits | null {
  const store = storage();
  if (store === null) return null;

  const raw = store.getItem(lostEditsKey(userId));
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

/** Erases the user's trace: edits applied or deliberately rejected. */
export function clearLostEdits(userId: number): void {
  storage()?.removeItem(lostEditsKey(userId));
}

/** Erases the user's trace only if it is an unconfirmed one: the same page came back with its edits in memory. */
export function clearUnconfirmedEdits(userId: number): void {
  if (peekLostEdits(userId)?.unconfirmed === true) clearLostEdits(userId);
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
    if (edits.length === 0) continue;

    slices.push({
      tableInstanceId: item.tableInstanceId,
      periodKey: item.periodKey,
      edits,
    });
  }

  return slices;
}

function isEdit(value: unknown): value is PendingEdit {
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
