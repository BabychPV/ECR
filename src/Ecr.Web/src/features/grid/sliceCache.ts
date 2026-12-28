import type { Query, QueryClient } from '@tanstack/react-query';
import { isSliceKey, queryKeys, sliceAddressOf, slicePartOf } from '@/api/queryKeys';
import type { DocumentTableDto, TableSliceDto } from '@/api/types';
import { loadedPages, markPagesStale, storeOpened, writeCountOf } from './paging/pagedRows';
import type { SliceFrame } from './paging/pageFetch';
import { keepSliceRead } from './sliceReadTime';

/**
 * Targeted slice invalidation (`CL-02`, `DIRECTIVE-14-ARCH.md` §3.5).
 *
 * ⛔ What is fixed here. Three places —`ImportPanel`, `SheetActions`,
 * `PeriodsPage` — called `invalidateQueries({ queryKey: ['table-slice'] })`,
 * i.e. a match by PREFIX: every mounted slice falls under it. On a
 * document of the current size that is up to 91 tables, all refetched
 * at once — the heaviest query in the system, one per table.
 *
 * ⚠ `refetchType` defaults to `'active'`, i.e. only slices with a mounted
 * observer are refetched. That is already a filter, but an insufficient one:
 * `SheetTables` mounts grids on scroll and does NOT unmount them (unsaved
 * edits and Undo history live there), so the number of "active" ones on a sheet is exactly
 * as many tables as the person has scrolled past.
 *
 * **What this module does.** Splits slices in two:
 *   • within the intent (the same document/sheet/period) — regular
 *     invalidation with a refetch of the active ones;
 *   • the rest — `refetchType: 'none'`: marked stale but with no
 *     request at all. They are re-read on their own when the grid is next mounted
 *     (switching sheets unmounts the previous sheet's grids).
 */

// ✎ D-132 budget: the slice cache policy lives in `./sliceCachePolicy` (set by `app/queryClient`, i.e. the entry chunk),
// so that the rest of this module is not shipped in every route. Re-export — for existing imports.
export { applySliceCachePolicy } from './sliceCachePolicy';

/** Where the change landed. */
interface SliceScope {
  /** Period; there is no reason to refetch slices of other periods. */
  readonly periodKey: number;

  /** Document; `undefined` — the intent is wider than a document (project recalculation). */
  readonly documentId?: number;

  /** Document sheet; `undefined` — all sheets of the document. */
  readonly sheetDefId?: number;
}

/**
 * Table instances within the intent; `null` — the list is unknown.
 *
 * ⚠ The list is taken from the ALREADY read cache (`['document-tables', …]`, the
 * same key that `DocumentPage` holds), not from a new request: invalidation
 * has no right to hit the network itself just to decide whom not to ask.
 *
 * ⚠ An empty cache is enough to honestly answer "don't know" (`null`), and
 * then the intent narrows by period only — the old behaviour within one
 * period, no worse than it.
 */
function tablesInScope(client: QueryClient, scope: SliceScope): ReadonlySet<number> | null {
  if (scope.documentId === undefined) return null;

  const tables = client.getQueryData<DocumentTableDto[]>([
    'document-tables',
    scope.documentId,
    scope.periodKey,
  ]);

  if (tables === undefined) return null;

  const ids = new Set<number>();
  for (const table of tables) {
    if (scope.sheetDefId !== undefined && table.sheetDefId !== scope.sheetDefId) continue;
    ids.add(table.tableInstanceId);
  }

  return ids;
}

/**
 * F337: the tables of source events of a year document have an instance for every month, and a recalculation, an import or a decision for the
 * page period changes what the month on the screen shows. Their instances belong to the intent whichever month they are of.
 */
function eventMonthsInScope(client: QueryClient, scope: SliceScope): ReadonlySet<number> {
  const ids = new Set<number>();
  if (scope.documentId === undefined) return ids;
  for (const [key, tables] of client.getQueriesData<DocumentTableDto[]>({ queryKey: ['document-tables', scope.documentId] })) {
    if (!Array.isArray(tables) || Math.trunc(Number(key[2]) / 100) !== Math.trunc(scope.periodKey / 100)) continue;
    for (const table of tables) {
      if (!Array.isArray(table.monthInstances) || (scope.sheetDefId !== undefined && table.sheetDefId !== scope.sheetDefId)) continue;
      ids.add(table.tableInstanceId);
      for (const month of table.monthInstances) ids.add(month.tableInstanceId);
    }
  }

  return ids;
}

/**
 * Refetches slices within the intent; only marks the rest stale.
 *
 * ⚠ Two calls rather than one with `predicate`: `refetchType` is set for the WHOLE
 * call, and "refetch these but not those" cannot be expressed any other way.
 */
export async function invalidateSlices(client: QueryClient, scope: SliceScope): Promise<void> {
  await invalidateScopes(client, [scope]);
}

/**
 * L3: recalculating a document writes to SEVERAL periods (one formula job per document) - all of them are in the intent in one
 * pass. ⚠ Not a loop over `invalidateSlices`: the second call would mark the first period's slices "stale without
 * refetch" (they are outside ITS intent) and wipe out the refetch just started.
 */
export async function invalidateSlicesForPeriods(
  client: QueryClient,
  documentId: number,
  periodKeys: readonly number[],
): Promise<void> {
  await invalidateScopes(
    client,
    [...new Set(periodKeys)].map((periodKey) => ({ documentId, periodKey })),
  );
}

/**
 * PERF-09: the "single flight" state of invalidation per query client.
 *
 * ⛔ What is fixed. `invalidateQueries` has `cancelRefetch: true` by default: every new call ABORTS
 * the slice request already in flight and sends the same one again. The server has already started working on the aborted one (≈ 20 sequential
 * DB calls per slice), so N events in a row (job completion, someone else's status transition, recalculation, import)
 * cost the server N full slices per visible table, and give the client no extra result.
 *
 * ⚠ Now: while a refetch is in flight, new intents are only RECORDED, and after it finishes they are run in ONE
 * merged pass. That is ≤ 2 requests per slice per event series, and no response "from before the event" passed off as
 * fresh: a pass that started AFTER the event sees its effects.
 */
interface Flight {
  running: boolean;
  queued: { scopes: SliceScope[]; waiters: { resolve: () => void; reject: (reason: unknown) => void }[] } | null;
}

const flights = new WeakMap<QueryClient, Flight>();

/** Intents deferred while the tab is hidden: query client → what to re-read when the tab is visible again. */
const deferredWhileTabHidden = new Map<QueryClient, SliceScope[]>();

function isTabHidden(): boolean {
  return typeof document !== 'undefined' && document.visibilityState === 'hidden';
}

/**
 * PERF-09: a hidden tab does not re-read slices (up to 91 requests for a screen nobody sees) — all slices just
 * become stale, and the intents are re-read ONCE when the tab is visible again.
 */
function deferWhileTabHidden(client: QueryClient, scopes: readonly SliceScope[]): Promise<void> {
  const known = deferredWhileTabHidden.get(client);
  if (known !== undefined) {
    known.push(...scopes);
  } else {
    deferredWhileTabHidden.set(client, [...scopes]);
    const onVisible = (): void => {
      if (isTabHidden()) return;
      document.removeEventListener('visibilitychange', onVisible);
      const pending = deferredWhileTabHidden.get(client) ?? [];
      deferredWhileTabHidden.delete(client);
      void invalidateScopes(client, pending);
    };
    document.addEventListener('visibilitychange', onVisible);
  }
  recordMissedWhileHidden(client);

  return client.invalidateQueries({ predicate: (query) => isSliceKey(query.queryKey), refetchType: 'none' });
}

function invalidateScopes(client: QueryClient, scopes: readonly SliceScope[]): Promise<void> {
  if (isTabHidden()) return deferWhileTabHidden(client, scopes);

  let flight = flights.get(client);
  if (flight === undefined) {
    flight = { running: false, queued: null };
    flights.set(client, flight);
  }

  const current = flight;
  if (current.running) {
    const queued = (current.queued ??= { scopes: [], waiters: [] });
    queued.scopes.push(...scopes);

    return new Promise<void>((resolve, reject) => queued.waiters.push({ resolve, reject }));
  }

  current.running = true;

  return runInvalidate(client, scopes).finally(() => void drainFlight(client, current));
}

/** Runs the intents accumulated during the flight in one pass; repeats until new ones stop. */
async function drainFlight(client: QueryClient, flight: Flight): Promise<void> {
  while (flight.queued !== null) {
    const queued = flight.queued;
    flight.queued = null;
    try {
      await runInvalidate(client, queued.scopes);
      for (const waiter of queued.waiters) waiter.resolve();
    } catch (error) {
      for (const waiter of queued.waiters) waiter.reject(error);
    }
  }
  flight.running = false;
}

async function runInvalidate(client: QueryClient, scopes: readonly SliceScope[]): Promise<void> {
  // ⚠ Intents from different documents/sheets of the same period are NOT merged by period: each has its own table list.
  const entries = scopes.map((scope) => ({
    periodKey: scope.periodKey,
    ids: tablesInScope(client, scope),
    months: eventMonthsInScope(client, scope),
  }));

  const inScope = (query: Query): boolean => {
    const address = sliceAddressOf(query.queryKey);
    if (address === null) return false;

    return entries.some(
      (entry) =>
        (entry.periodKey === address.periodKey && (entry.ids === null || entry.ids.has(address.tableInstanceId))) ||
        entry.months.has(address.tableInstanceId),
    );
  };

  // C1-01: within the intent only VISIBLE slices are refetched. Hidden grids of the "single
  // table" mode (`display: none` in `SheetTables`) are only marked stale and re-read on their own
  // when shown again (`DocumentGrid`, effect on `hidden`).
  await client.invalidateQueries({ predicate: (query) => inScope(query) && !isHiddenSlice(query) });

  // X2-05: a hidden slice whose invalidation was SKIPPED (recalculation, import) is the only one
  // that needs re-reading on show; the save itself also leaves `isInvalidated`.
  recordMissedWhileHidden(client);

  await client.invalidateQueries({
    predicate: (query) => isSliceKey(query.queryKey) && (!inScope(query) || isHiddenSlice(query)),
    refetchType: 'none',
  });
}

/**
 * LIVE-REFRESH B2/B3: re-read EXACTLY the named slices (the sheet's "Refresh" button, the "Updated by …" banner).
 *
 * ⚠ The same cache keys that `DocumentGrid` holds: a refetch without reloading the page. A visible
 * mounted slice is refetched; a hidden one (`C1-01`) only becomes stale and is re-read on show
 * (`takeMissedInvalidation`); an unmounted one is stale and will read fresh data itself on mount.
 *
 * ⚠ Unsaved edits live NOT in the slice but in `pendingStore` — a refetch does not touch them; a cell that
 * someone else changed in the meantime follows the current conflict rule (`knownVersions.ts`, AN-39/L8-20).
 */
export async function refreshSlices(
  client: QueryClient,
  periodKey: number,
  tableInstanceIds: Iterable<number>,
): Promise<void> {
  const ids = new Set(tableInstanceIds);
  if (ids.size === 0) return;

  const named = (query: Query): boolean => {
    const address = sliceAddressOf(query.queryKey);

    return address !== null && address.periodKey === periodKey && ids.has(address.tableInstanceId);
  };

  for (const query of client.getQueryCache().findAll({ predicate: (candidate) => named(candidate) && isHiddenSlice(candidate) })) {
    const address = sliceAddressOf(query.queryKey);
    if (address !== null) missedWhileHidden.add(sliceId(address.tableInstanceId, address.periodKey));
  }

  await Promise.all([
    client.invalidateQueries({ predicate: (query) => named(query) && !isHiddenSlice(query) }),
    client.invalidateQueries({ predicate: (query) => named(query) && isHiddenSlice(query), refetchType: 'none' }),
  ]);
}

/**
 * Slices whose grids are mounted but hidden (`C1-01`): key `tableInstanceId:periodKey` →
 * how many hidden observers hold it.
 *
 * ⛔ A registry of HIDDEN ones specifically, not visible ones: a slice nobody declared anything about (another
 * consumer, the "all tables" stack, a test) keeps the old behaviour — it is refetched. A mistake in
 * registration may cost an extra request, but not stale data on screen.
 *
 * ⚠ A counter, not a set: two grids of one slice (theoretically) must not clear the mark for
 * each other.
 */
const hiddenSlices = new Map<string, number>();

function sliceId(tableInstanceId: number, periodKey: number): string {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

/**
 * Hidden slices touched by a FOREIGN invalidation (`invalidateSlices`, `markSlicesStale`) — and
 * not yet re-read on show (`X2-05`).
 *
 * ⛔ A slice gets `isInvalidated` after EVERY own save too (`applyPatchLocally`
 * marks it stale without a request), so by the mark alone a grid that became visible again
 * re-read the heaviest `GET` in the system even though it had missed nothing. A missed invalidation is only
 * one that passed through here while the grid was hidden.
 */
const missedWhileHidden = new Set<string>();

function recordMissedWhileHidden(client: QueryClient): void {
  for (const query of client.getQueryCache().findAll({ predicate: (candidate) => isHiddenSlice(candidate) })) {
    const address = sliceAddressOf(query.queryKey);
    if (address !== null) missedWhileHidden.add(sliceId(address.tableInstanceId, address.periodKey));
  }
}

/** Whether the slice's invalidation was missed while the grid was hidden; reading clears the mark. */
export function takeMissedInvalidation(tableInstanceId: number, periodKey: number): boolean {
  return missedWhileHidden.delete(sliceId(tableInstanceId, periodKey));
}

function isHiddenSlice(query: Query): boolean {
  const address = sliceAddressOf(query.queryKey);
  if (address === null) return false;

  return (hiddenSlices.get(sliceId(address.tableInstanceId, address.periodKey)) ?? 0) > 0;
}

/**
 * Marks the slice hidden; returns a function that clears the mark (for effect cleanup).
 *
 * A hidden slice is not refetched by `invalidateSlices`, only becomes stale.
 */
export function markSliceHidden(tableInstanceId: number, periodKey: number): () => void {
  const id = sliceId(tableInstanceId, periodKey);
  hiddenSlices.set(id, (hiddenSlices.get(id) ?? 0) + 1);

  let released = false;

  return () => {
    if (released) return;
    released = true;

    const left = (hiddenSlices.get(id) ?? 1) - 1;
    if (left > 0) hiddenSlices.set(id, left);
    else hiddenSlices.delete(id);
  };
}

/**
 * Marks ALL slices stale without requesting any.
 *
 * ⚠ For intents wider than a period: recalculating the whole project (`periodKey:
 * null` in the request) touches any document of any period, and there is no honest
 * narrowing here. But there is nothing to refetch either: the screen it is
 * started from is administrative, no grid is mounted on it, and those that
 * mount later will read fresh data themselves.
 */
export async function markSlicesStale(client: QueryClient): Promise<void> {
  recordMissedWhileHidden(client);
  await client.invalidateQueries({ queryKey: queryKeys.slices.all(), refetchType: 'none' });
}

/**
 * PERF-08: marks the document's slices for the period stale WITHOUT a refetch.
 *
 * ⚠ For the case "the job follower gave up, and it is unknown whether a grid exists that will finish the job": a mounted visible
 * grid picks the job up with its own observer, and an unmounted one reads fresh data on mount — unlike
 * `invalidateSlicesForPeriods` this does not hit the server with 91 requests for a job that may still be queued.
 */
export async function markDocumentPeriodStale(client: QueryClient, documentId: number, periodKey: number): Promise<void> {
  const ids = tablesInScope(client, { documentId, periodKey });
  recordMissedWhileHidden(client);
  await client.invalidateQueries({
    predicate: (query) => {
      const address = sliceAddressOf(query.queryKey);

      return address !== null && address.periodKey === periodKey && (ids === null || ids.has(address.tableInstanceId));
    },
    refetchType: 'none',
  });
}

/**
 * ✎ fx-cell-commit-3-requests (cell commit ≤ 3 requests): visible mounted tables of the document for the period — those that
 * invalidation would refetch at the end of the edit job. `settle` reads them on the server together with the job end (`…/settle?tables=`).
 * Value: the table's write counter (`writeCountOf`) at request time (review #1166 guard).
 *
 * ⚠ Empty (request nothing — re-read at the job end as before) when the tab is hidden, the document's table list
 * has not been read yet, or there are more visible tables than `max` (the server returns no more; some would give separate requests anyway).
 * ✎ Paging: keyed on the `'frame'` entry (the grid's observer). `settle` returns WHOLE tables, so only tables that fit in one page
 * can be settled; a visible table bigger than a page empties the set (re-read as before: frame + visible pages, R6).
 */
export function visibleSlicesOf(client: QueryClient, documentId: number, periodKey: number, max: number): Map<number, number> {
  const found = new Map<number, number>();
  if (isTabHidden()) return found;
  const ids = tablesInScope(client, { documentId, periodKey });
  if (ids === null) return found;
  for (const query of client.getQueryCache().findAll({ predicate: (candidate) => slicePartOf(candidate.queryKey) === 'frame' })) {
    const address = sliceAddressOf(query.queryKey);
    if (address === null || address.periodKey !== periodKey || !ids.has(address.tableInstanceId)) continue;
    if (!query.isActive() || isHiddenSlice(query)) continue;
    const frame = query.state.data as SliceFrame | undefined;
    if (frame === undefined || frame.totalRows > frame.pageRows) return new Map();
    found.set(address.tableInstanceId, writeCountOf(client, address));
  }

  return found.size > max ? new Map() : found;
}

/**
 * ✎ fx-cell-commit-3-requests: the edit job's end brought tables read by the server AFTER it (`settle`) — they go into the cache
 * instead of a refetch (`invalidateSlicesForPeriods`). Returns `false` (nothing changed — re-read as before) if what was
 * received does NOT cover all visible mounted tables of the written periods or one of them is being read right now (an older read
 * arriving later would overwrite the fresh one).
 *
 * ⚠ The remaining entries (hidden, unmounted, outside the intent, other pages and totals — R6) — as in `runInvalidate`: stale
 * without a request, so a cached off-screen page is re-read on scroll-back.
 *
 * ⛔ Review #1166 (MED, same class as `G1-01` in `applyPatchLocally`): a write WITHOUT a job (AN-142 anchor text, row add /
 * delete) committed between the server read and the response is already in the cache but not in the `settle` response: its table
 * would erase the value or row and roll back `rowVersion` (the next edit — `409`). So a table whose cache changed after the
 * request (`seen` — `writeCountOf` at request time) is NOT taken from the response — it is re-read as before.
 */
export function applyFreshSlices(
  client: QueryClient,
  documentId: number,
  periodKeys: readonly number[],
  slices: readonly TableSliceDto[],
  seen: ReadonlyMap<number, number>,
): boolean {
  if (isTabHidden()) return false;
  const all = [...new Set(periodKeys)].map((periodKey) => ({ periodKey, ids: tablesInScope(client, { documentId, periodKey }) }));
  // ✎ ux-b48-commit-requests: a period whose table list the page did not read (a "year" document month written by recalculation) has no
  // mounted tables — the `settle` response need not cover it; those with a visible table but no list — re-read as before.
  const unknown = all.filter((scope) => scope.ids === null);
  const mounted = (periodKey: number): boolean =>
    client.getQueryCache().findAll({ predicate: (query) => sliceAddressOf(query.queryKey)?.periodKey === periodKey && query.isActive() }).length > 0;
  if (unknown.some((scope) => mounted(scope.periodKey))) return false;
  const scopes = all.filter((scope) => scope.ids !== null);
  const byTable = new Map(slices.map((slice) => [slice.tableInstanceId, slice]));
  const targets: { address: { tableInstanceId: number; periodKey: number }; frame: SliceFrame; slice: TableSliceDto }[] = [];
  for (const query of client.getQueryCache().findAll({ predicate: (candidate) => slicePartOf(candidate.queryKey) === 'frame' })) {
    const address = sliceAddressOf(query.queryKey);
    if (address === null || !scopes.some((scope) => scope.periodKey === address.periodKey && scope.ids?.has(address.tableInstanceId) === true)) continue;
    if (!query.isActive() || isHiddenSlice(query)) continue;
    const slice = byTable.get(address.tableInstanceId);
    const frame = query.state.data as SliceFrame | undefined;
    if (slice === undefined || frame === undefined || slice.periodKey !== address.periodKey || query.state.fetchStatus === 'fetching') return false;
    if (seen.get(address.tableInstanceId) !== writeCountOf(client, address)) return false;
    // The whole table in one page only, and in the same order (no rowset token in `settle`: the row keys must match the page).
    if (slice.rows.length > frame.pageRows || !sameOrder(client, address, frame, slice)) return false;
    targets.push({ address, frame, slice });
  }

  const written = new Set<string>();
  for (const { address, frame, slice } of targets) {
    void markPagesStale(client, address);
    storeOpened(client, address, { ...frame, slice: keepSliceRead(slice, { ...slice, rows: [] }), totalRows: slice.rows.length }, { from: 0, rowsetToken: frame.rowsetToken, slice });
    written.add(sliceId(address.tableInstanceId, address.periodKey));
  }
  recordMissedWhileHidden(client);
  // Written tables: their page 0 and frame are fresh; everything else of theirs was marked stale above (R6).
  void client.invalidateQueries({
    predicate: (query) => {
      const address = sliceAddressOf(query.queryKey);
      return isSliceKey(query.queryKey) && !written.has(sliceId(address?.tableInstanceId ?? 0, address?.periodKey ?? 0));
    },
    refetchType: 'none',
  });

  return true;
}

/** Whether the settled rows are the cached page 0 in the same order (then the cached `rowsetToken` still names them). */
function sameOrder(client: QueryClient, at: { tableInstanceId: number; periodKey: number }, frame: SliceFrame, slice: TableSliceDto): boolean {
  if (slice.rows.length !== frame.totalRows) return false;
  const page = loadedPages(client, at, frame.rowsetToken).get(0)?.page;
  if (page === undefined) return frame.totalRows === 0;

  return page.slice.rows.length === slice.rows.length && page.slice.rows.every((row, i) => row.rowKey === slice.rows[i]?.rowKey);
}
