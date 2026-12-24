import type { Query, QueryClient } from '@tanstack/react-query';
import { queryKeys, sliceAddressOf, slicePartOf } from '@/api/queryKeys';
import type { RowDto, TableSliceDto } from '@/api/types';
import { fetchOpen, pageOf, type CompactRowsPageDto, type SliceFrame, type SlicePage } from './pageFetch';
import { mergeLoaded } from './pagedSource';
import { takeMissedInvalidation } from '../sliceCache';
import { keepSliceRead, sliceReadAt } from '../sliceReadTime';

/** Pages kept per view (DESIGN §1): the rest leave the cache, least recently used first. */
export const PageLru = 12;

export interface SliceAddress {
  readonly tableInstanceId: number;
  readonly periodKey: number;
}

/**
 * Rows read by key (`POST …/rows/by-keys`) for edits, restore and dialogs: page entries of this pseudo-view. They have no place in
 * the natural order (the grid never shows them as such), but `findLoadedRow`/`updatePagesWithRows` see them like any page.
 */
export const KeyedView = 'by-keys';

/**
 * Pages of a server query's view (DESIGN §2): `view:<n of the Apply>`. Read by key along the FROZEN order of the view, so another
 * natural order of the table does not move them: they stay when the rowset changes, stale like every page after a re-read.
 */
export const ViewPrefix = 'view:';
const inNaturalOrder = (token: unknown): boolean => token !== KeyedView && !String(token).startsWith(ViewPrefix);

/**
 * Writes per table (`inst:period` → count): frame writes, row writes of own edits and rowset changes; NOT plain page reads.
 * ⛔ G1-01 for pages: a page read that started before a write and lands after it would bring back old values and versions, so
 * the loader drops such a response (`writeCountOf` before/after) and reads the page again. Also the `settle` guard (review #1166).
 */
const writes = new WeakMap<QueryClient, Map<string, number>>();

const addressId = (at: SliceAddress): string => `${String(at.tableInstanceId)}:${String(at.periodKey)}`;

/**
 * Creates the page entry WITH a `queryFn` and writes it. Pages are written by the loader, but a page entry is a query like any other:
 * an explicit `refetchQueries` over the table prefix must not fail on a missing `queryFn` (it hung the grid in a retry loop). The
 * entry's own "read" keeps its rows: the table's re-read is the frame's, which marks the pages stale (R6) or rewrites page 0 - the
 * loader then re-reads the visible ones by position.
 */
export function writePage(client: QueryClient, queryKey: readonly unknown[], page: SlicePage): void {
  const cache = client.getQueryCache();
  if (cache.find({ queryKey, exact: true }) === undefined) {
    // ⛔ Not `?? page`: the entry would hold its first rows next to the current ones for as long as it lives.
    const queryFn = (): SlicePage => {
      const kept = client.getQueryData<SlicePage>(queryKey);
      if (kept === undefined) throw new Error('The page has left the cache.');
      return kept;
    };
    cache.build(client, { queryKey, queryFn, structuralSharing: false });
  }
  client.setQueryData(queryKey, page);
}

/** Frame reads started per table (`inst:period` → count): a read overtaken by a newer one stores nothing (G1-01, `frameQueryOptions`). */
const opens = new WeakMap<QueryClient, Map<string, number>>();

const countOf = (store: typeof writes, client: QueryClient, at: SliceAddress): number => store.get(client)?.get(addressId(at)) ?? 0;

function bump(store: typeof writes, client: QueryClient, at: SliceAddress): number {
  let byTable = store.get(client);
  if (byTable === undefined) store.set(client, (byTable = new Map()));
  const n = (byTable.get(addressId(at)) ?? 0) + 1;
  byTable.set(addressId(at), n);
  return n;
}

export function writeCountOf(client: QueryClient, at: SliceAddress): number {
  return countOf(writes, client, at);
}

function noteWrite(client: QueryClient, at: SliceAddress): void {
  bump(writes, client, at);
}

/** Last use of a page entry: the LRU order, not the write order. Weak: an entry that left the cache in any way leaves nothing here. */
const lastUsed = new WeakMap<Query, number>();
let tick = 0;

/** Pages the grid on the screen wants now, by table. ⛔ Never evicted: the loader would read them again, each pushing out the next. */
const wantedNow = new WeakMap<QueryClient, Map<string, { readonly token: string; readonly numbers: ReadonlySet<number> }>>();

/** `null` - the grid is gone. */
export function keepWanted(client: QueryClient, at: SliceAddress, token: string, numbers: Iterable<number> | null): void {
  let tables = wantedNow.get(client);
  if (tables === undefined) wantedNow.set(client, (tables = new Map()));
  if (numbers === null) tables.delete(addressId(at));
  else tables.set(addressId(at), { token, numbers: new Set(numbers) });
}

/** Page entries of the table (`viewToken` - of one view only). */
const isPageOf =
  (at: SliceAddress, viewToken?: string) =>
  (query: Query): boolean => {
    const address = sliceAddressOf(query.queryKey);
    return (
      address?.tableInstanceId === at.tableInstanceId &&
      address.periodKey === at.periodKey &&
      slicePartOf(query.queryKey) === 'page' &&
      (viewToken === undefined || query.queryKey[4] === viewToken)
    );
  };

function pagesOf(client: QueryClient, at: SliceAddress, viewToken?: string): Query[] {
  return client.getQueryCache().findAll({ predicate: isPageOf(at, viewToken) });
}

/** R7: pages of another order are of no use against the frame of `token` (positions moved); rows read by key and query views stay. */
function dropOtherOrders(client: QueryClient, at: SliceAddress, token: string): void {
  for (const old of pagesOf(client, at)) {
    if (old.queryKey[4] !== token && inNaturalOrder(old.queryKey[4])) client.removeQueries({ queryKey: old.queryKey, exact: true });
  }
}

/** Marks pages as used (the visible ones on every viewport change), so the LRU keeps them. */
export function touchPages(client: QueryClient, at: SliceAddress, viewToken: string, numbers: Iterable<number>): void {
  for (const n of numbers) {
    const query = client.getQueryCache().find({ queryKey: queryKeys.slices.page(at.tableInstanceId, at.periodKey, viewToken, n), exact: true });
    if (query !== undefined) lastUsed.set(query, ++tick);
  }
}

/**
 * Seeds frame + the open response's rows (one request). Rows are cut into `frame.pageRows` pages; a short last piece is kept
 * for display but is not `complete`, so the loader reads that page in full.
 */
export function storeOpened(client: QueryClient, at: SliceAddress, frame: SliceFrame, page: SlicePage | null): void {
  client.setQueryData(queryKeys.slices.frame(at.tableInstanceId, at.periodKey), frame);
  noteWrite(client, at);
  dropOtherOrders(client, at, frame.rowsetToken);
  if (page === null) return;
  const rows = page.slice.rows;
  const numbers: number[] = [];
  for (let from = 0, n = 0; from < rows.length; from += frame.pageRows, n += 1) {
    const part = rows.slice(from, from + frame.pageRows);
    writePage(client, queryKeys.slices.page(at.tableInstanceId, at.periodKey, frame.rowsetToken, n), {
      ...page,
      from,
      slice: keepSliceRead(page.slice, { ...page.slice, rows: part }),
    });
    numbers.push(n);
  }
  touchPages(client, at, frame.rowsetToken, numbers);
}

/**
 * Stores a page response. ⛔ R7: `frame` owns `totalRows`/`rowsetToken` - a page with `rowsetChanged` (or another token)
 * writes them into the frame BEFORE its rows are stored, and pages of the old token leave the cache: frame and pages never disagree.
 */
export function storePage(client: QueryClient, at: SliceAddress, dto: CompactRowsPageDto): SlicePage | null {
  const frame = syncFrame(client, at, dto);
  if (frame === undefined) return null;
  const page = pageOf(frame, dto);
  const n = Math.floor((dto.from ?? 0) / frame.pageRows);
  writePage(client, queryKeys.slices.page(at.tableInstanceId, at.periodKey, dto.rowsetToken, n), page);
  touchPages(client, at, dto.rowsetToken, [n]);
  evict(client, at, dto.rowsetToken);

  return page;
}

/** R7 for any rows response: a changed rowset goes into the frame first and pages of the old order leave the cache. */
export function syncFrame(client: QueryClient, at: SliceAddress, dto: CompactRowsPageDto): SliceFrame | undefined {
  const frameKey = queryKeys.slices.frame(at.tableInstanceId, at.periodKey);
  const frame = client.getQueryData<SliceFrame>(frameKey);
  if (frame === undefined) return undefined;
  if (dto.rowsetChanged === true || dto.rowsetToken !== frame.rowsetToken || dto.totalRows !== frame.totalRows) {
    client.setQueryData<SliceFrame>(frameKey, { ...frame, totalRows: dto.totalRows, rowsetToken: dto.rowsetToken });
    noteWrite(client, at);
    dropOtherOrders(client, at, dto.rowsetToken);
  }

  return frame;
}

/** Keeps the `PageLru` most recently used pages of the view and every wanted one; the view state (`'view'`) is never touched here (R4). */
export function evict(client: QueryClient, at: SliceAddress, viewToken: string): void {
  const wanted = wantedNow.get(client)?.get(addressId(at));
  const pages = pagesOf(client, at, viewToken).sort((a, b) => (lastUsed.get(b) ?? 0) - (lastUsed.get(a) ?? 0));
  for (const query of pages.slice(PageLru)) {
    if (wanted?.token === viewToken && wanted.numbers.has(query.queryKey[5] as number)) continue;
    client.removeQueries({ queryKey: query.queryKey, exact: true });
  }
}

/** Loaded pages of the view by number (stale and partial ones included: they are shown until the full re-read lands). */
export function loadedPages(
  client: QueryClient,
  at: SliceAddress,
  viewToken: string,
): Map<number, { page: SlicePage; stale: boolean; complete: boolean }> {
  const out = new Map<number, { page: SlicePage; stale: boolean; complete: boolean }>();
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  for (const query of pagesOf(client, at, viewToken)) {
    const page = query.state.data as SlicePage | undefined;
    if (page === undefined) continue;
    const expected = frame === undefined ? 0 : Math.min(frame.pageRows, frame.totalRows - page.from);
    // A failed re-read (explicit refetch of the table) leaves old rows: shown, but stale.
    const stale = query.state.isInvalidated || query.state.status === 'error';
    out.set(query.queryKey[5] as number, { page, stale, complete: page.slice.rows.length >= expected });
  }

  return out;
}

/**
 * The loaded row by `rowKey` (any page of any view); `undefined` - not loaded, read it with `by-keys`. `fresh` - only from an entry
 * that is not invalidated (a write needs the current `rowVersion`).
 */
export function findLoadedRow(
  client: QueryClient,
  at: SliceAddress,
  rowKey: string,
  fresh = false,
): { row: RowDto; page: SlicePage } | undefined {
  for (const query of pagesOf(client, at)) {
    if (fresh && query.state.isInvalidated) continue;
    const page = query.state.data as SlicePage | undefined;
    const row = page?.slice.rows.find((candidate) => candidate.rowKey === rowKey);
    if (page !== undefined && row !== undefined) return { row, page };
  }

  return undefined;
}


/** The view of a query is left (cleared, applied again): its pages go. */
export function dropView(client: QueryClient, at: SliceAddress, viewToken: string): void {
  client.removeQueries({ predicate: isPageOf(at, viewToken) });
}

/** When the read of the oldest of `pages` began; `null` - no page. */
export function oldestReadAt(pages: readonly SlicePage[]): number | null {
  return pages.length === 0 ? null : Math.min(...pages.map((page) => sliceReadAt(page.slice)));
}

/** Row keys of a page, collected once: a view asks about its rows on every scroll event. Weak: they leave with the page. */
const keysOfPage = new WeakMap<SlicePage, ReadonlySet<string>>();

function rowKeysOf(query: Query): ReadonlySet<string> {
  const page = query.state.data as SlicePage | undefined;
  if (page === undefined) return new Set();
  let keys = keysOfPage.get(page);
  if (keys === undefined) keysOfPage.set(page, (keys = new Set(page.slice.rows.map((row) => row.rowKey))));

  return keys;
}

const isStale = (query: Query): boolean => query.state.isInvalidated || query.state.status === 'error';

/** Whether every one of `rowKeys` is loaded in some page that is not stale (`any` - stale ones count too). */
export function rowsLoaded(client: QueryClient, at: SliceAddress, rowKeys: readonly string[], any: boolean): boolean {
  const pages = pagesOf(client, at).filter((query) => any || !isStale(query)).map(rowKeysOf);

  return rowKeys.every((rowKey) => pages.some((keys) => keys.has(rowKey)));
}

/**
 * When the oldest page was read that still shows some of `rowKeys` although it is stale (no fresh page has them); `null` - none does.
 * No stale page, the usual case: no row is looked at.
 */
export function outdatedReadAt(client: QueryClient, at: SliceAddress, rowKeys: readonly string[]): number | null {
  const pages = pagesOf(client, at);
  const stale = pages.filter(isStale);
  if (stale.length === 0) return null;
  const fresh = pages.filter((query) => !isStale(query)).map(rowKeysOf);
  const old = rowKeys.filter((rowKey) => !fresh.some((keys) => keys.has(rowKey)));

  return oldestReadAt(stale.filter((query) => old.some((rowKey) => rowKeysOf(query).has(rowKey))).map((query) => query.state.data as SlicePage));
}

/** Every page entry of the table (all views, by-key rows too) becomes stale without a request: the next read takes fresh rows. */
export function markPagesStale(client: QueryClient, at: SliceAddress): Promise<void> {
  return client.invalidateQueries({ predicate: isPageOf(at), refetchType: 'none' });
}

/** Page entries of the table with their keys (snapshots for an optimistic write and its rollback). */
export function pageEntriesOf(client: QueryClient, at: SliceAddress): { queryKey: readonly unknown[]; page: SlicePage }[] {
  return pagesOf(client, at).flatMap((query) => {
    const page = query.state.data as SlicePage | undefined;
    return page === undefined ? [] : [{ queryKey: query.queryKey, page }];
  });
}

/**
 * `applyPatchToPage`: `update` runs on every page entry holding one of `rowKeys` (a row may be in a page of the natural order
 * and of a filtered view); no refetch. Returns how many pages changed.
 */
export function updatePagesWithRows(
  client: QueryClient,
  at: SliceAddress,
  rowKeys: { has(rowKey: string): boolean },
  update: (slice: TableSliceDto) => TableSliceDto,
  write = true,
): number {
  let changed = 0;
  for (const query of pagesOf(client, at)) {
    const page = query.state.data as SlicePage | undefined;
    if (page === undefined || !page.slice.rows.some((row) => rowKeys.has(row.rowKey))) continue;
    const slice = update(page.slice);
    if (slice === page.slice) continue;
    // A page marked stale (recalculation, R6) stays stale after an own edit lands in it: the loader still re-reads its other rows.
    const stale = query.state.isInvalidated;
    client.setQueryData<SlicePage>(query.queryKey, { ...page, slice: keepSliceRead(page.slice, slice) });
    if (stale) void client.invalidateQueries({ queryKey: query.queryKey, exact: true, refetchType: 'none' });
    changed += 1;
  }
  if (changed > 0 && write) noteWrite(client, at);

  return changed;
}

/**
 * R6: after `settle` wrote the visible pages, every OTHER page and totals entry of the table is marked stale without a request:
 * a cached off-screen page is re-read on scroll-back instead of showing pre-recalculation values.
 */
export function invalidateUnsettled(client: QueryClient, at: SliceAddress, settled: ReadonlySet<string>): Promise<void> {
  return client.invalidateQueries({
    predicate: (query) => {
      const address = sliceAddressOf(query.queryKey);
      const part = slicePartOf(query.queryKey);
      return (
        address?.tableInstanceId === at.tableInstanceId &&
        address.periodKey === at.periodKey &&
        (part === 'page' || part === 'totals') &&
        !settled.has(query.queryHash)
      );
    },
    refetchType: 'none',
  });
}

// ── Rows of the table for readers (DESIGN §3/§6): the frame query, rows by key, the loaded slice ─────────────────────────────

/**
 * Rows asked with the open request (frame + page 0 in ONE request, DESIGN §1). The server cuts its page size from Options
 * (`pageRows` in the frame); rows past `pageRows` are stored as a partial next page and re-read in full when needed.
 */
export const OpenRows = 100;

/** `POST …/rows/by-keys` takes at most this many keys per call (`Documents:Paging:MaxRows`); more - in sequential chunks. */
export const MaxRowsPerRequest = 2000;

/**
 * The `'frame'` query of a table, shared by the grid and every reader that needs columns before the grid mounted (dialogs, restore):
 * whoever reads first pays the open request, the rest take the cache.
 *
 * - no frame yet - open (`compact?rows=OpenRows`): frame + page 0 from one response;
 * - a re-read of a table that fits in one page - the same open (one request, as before paging);
 * - a re-read of a bigger table - the frame alone (`rows=0`); every page entry becomes stale first, so the visible pages are
 *   re-read by the grid's loader and cached off-screen pages on scroll-back (R6).
 */
export function frameQueryOptions(client: QueryClient, documentId: number, at: SliceAddress) {
  const queryKey = queryKeys.slices.frame(at.tableInstanceId, at.periodKey);

  return {
    queryKey,
    // Perf: see `applySliceCachePolicy` (`replaceEqualDeep` on maps with tens of thousands of keys).
    structuralSharing: false,
    // ⛔ No `signal`: a query whose `signal` was read is CANCELLED when its last observer unmounts, and the grid's remount (lazy
    // tables, a re-keyed sheet) then paid a second open request (e2e `lazyTables`: 2 grids, 4 opens). The read runs to its end.
    queryFn: async (): Promise<SliceFrame> => {
      const cached = client.getQueryData<SliceFrame>(queryKey);
      const rows = cached === undefined ? OpenRows : cached.totalRows <= cached.pageRows ? cached.pageRows : 0;
      const before = writeCountOf(client, at);
      const started = bump(opens, client, at);
      const opened = await fetchOpen(documentId, at.tableInstanceId, rows);
      // ⛔ G1-01: a read overtaken by a newer one (an own write re-reads with `refetchType: 'all'`, cancelling this one) writes
      // NOTHING - its response may predate the write; the newer read stores. A write that landed meanwhile without a re-read
      // (colour, by-key rows): the frame is stored, its rows are not - the pages are only marked stale and re-read.
      if (countOf(opens, client, at) !== started) return opened.frame;
      const raced = writeCountOf(client, at) !== before;
      if (cached !== undefined || raced) await markPagesStale(client, at);
      storeOpened(client, at, opened.frame, raced && cached !== undefined ? null : opened.page);

      return opened.frame;
    },
  } as const;
}

/** The frame from the cache, else read (open request) - for readers outside the grid. */
export function ensureFrame(client: QueryClient, documentId: number, at: SliceAddress): Promise<SliceFrame> {
  const cached = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (cached !== undefined) return Promise.resolve(cached);

  return client.fetchQuery(frameQueryOptions(client, documentId, at));
}

/** Keys of rows that are not loaded or only stale (a write needs them read first). */
export function missingRowKeys(client: QueryClient, at: SliceAddress, rowKeys: Iterable<string>): string[] {
  return [...new Set(rowKeys)].filter((rowKey) => rowKey !== '' && findLoadedRow(client, at, rowKey, true) === undefined);
}

/**
 * DESIGN §3 «materialize before writing»: rows named by key that are not loaded (or only stale) are read with `POST …/rows/by-keys`
 * (≤ `MaxRowsPerRequest` keys per call, sequential) before an edit goes out, so it carries the current `rowVersion`, permissions
 * and defaults. `fresh` - read them all anyway (restore checks versions against the server, not the cache).
 * Rows the server does not return do not exist (deleted) or are not readable.
 */
export async function ensureRows(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  rowKeys: Iterable<string>,
  options: { readonly fresh?: boolean } = {},
): Promise<void> {
  const wanted = options.fresh === true ? [...new Set(rowKeys)].filter((rowKey) => rowKey !== '') : missingRowKeys(client, at, rowKeys);
  if (wanted.length === 0) return;
  // The server's `Documents:Paging:MaxRows` (frame `paging.maxRows`) caps one call; 2000 is its default.
  const chunk = (await ensureFrame(client, documentId, at)).maxRows ?? MaxRowsPerRequest;
  // ⛔ Bundle (PSS-20): the by-key read is loaded with its first use - an edit of a row that is not loaded, restore, a dialog.
  const { readRowsByKeys } = await import('./byKeys');
  await readRowsByKeys(client, documentId, at, wanted, chunk);
}

/** The last merged slice by its frame, with the pages it was made of. Weak: it leaves with the frame. */
const merged = new WeakMap<SliceFrame, { readonly pages: readonly SlicePage[]; readonly slice: TableSliceDto }>();

/**
 * What used to be `getQueryData(slices.one(…))` for everything but display: the frame + every LOADED row (pages of the natural
 * order, then rows read by key). `undefined` - the table was never read. ⛔ Not the full table: a row that is not loaded is
 * absent here, exactly as it was absent before the slice arrived - call `ensureRows` first where a row must be known.
 * ⛔ The SAME object until a page changes: messages ask it once per line, and thousands of merges froze the tab.
 */
export function loadedSliceOf(client: QueryClient, at: SliceAddress): TableSliceDto | undefined {
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (frame === undefined) return undefined;
  const ordered = [...loadedPages(client, at, frame.rowsetToken).values()].map((entry) => entry.page);
  const keyed = pageEntriesOf(client, at)
    .filter((entry) => !inNaturalOrder(entry.queryKey[4]))
    .map((entry) => entry.page);

  const pages = [...ordered, ...keyed];
  const known = merged.get(frame);
  if (known !== undefined && known.pages.length === pages.length && known.pages.every((page, i) => page === pages[i])) return known.slice;
  const slice = mergeLoaded(frame, ordered, keyed);
  merged.set(frame, { pages, slice });

  return slice;
}

/**
 * `ensureRows` + `loadedSliceOf`: the slice to build a write from. ⛔ Synchronous (no `await`, no microtask) when every row is
 * loaded - the usual case: the save paths register their rows «in flight» right after this, and a second save started in the
 * same tick must see that (AN-104). A failed read leaves the rows unknown, as before paging (the edit's own `baseVersion`).
 */
export function sliceForRows(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  rowKeys: Iterable<string>,
): TableSliceDto | undefined | Promise<TableSliceDto | undefined> {
  const keys = [...rowKeys];
  if (missingRowKeys(client, at, keys).length === 0 || client.getQueryData(queryKeys.slices.frame(at.tableInstanceId, at.periodKey)) === undefined) {
    return loadedSliceOf(client, at);
  }

  return ensureRows(client, documentId, at, keys)
    .catch(() => undefined)
    .then(() => loadedSliceOf(client, at));
}

/**
 * ⛔ C1-01/X2-05: the grid is shown again after an invalidation it MISSED while hidden (recalculation, import) and its frame is
 * still invalidated - the table must be re-read first. `isInvalidated` alone is not enough: every own save leaves it too, and
 * going back to the grid must not cost a read then. Reading clears the mark.
 * ⚠ Bundle: this import of `sliceCache` (which imports this module) keeps both in ONE chunk (PSS-20).
 */
export function missedWhileHidden(client: QueryClient, at: SliceAddress): boolean {
  return (
    takeMissedInvalidation(at.tableInstanceId, at.periodKey) &&
    client.getQueryState(queryKeys.slices.frame(at.tableInstanceId, at.periodKey))?.isInvalidated === true
  );
}
