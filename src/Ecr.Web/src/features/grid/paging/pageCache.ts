import type { Query, QueryClient } from '@tanstack/react-query';
import { queryKeys, sliceAddressOf, slicePartOf } from '@/api/queryKeys';
import type { RowDto, TableSliceDto } from '@/api/types';
import { fetchRowsByKeys, fetchRowsPage, pageOf, type CompactRowsPageDto, type SliceFrame, type SlicePage } from './pageFetch';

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
 * Writes per table (`inst:period` → count): frame writes, row writes of own edits and rowset changes; NOT plain page reads.
 * ⛔ G1-01 for pages: a page read that started before a write and lands after it would bring back old values and versions, so
 * the loader drops such a response (`writeCountOf` before/after) and reads the page again. Also the `settle` guard (review #1166).
 */
const writes = new WeakMap<QueryClient, Map<string, number>>();

const addressId = (at: SliceAddress): string => `${String(at.tableInstanceId)}:${String(at.periodKey)}`;

/** Document of each table (`inst:period` → documentId): what a page entry's own `queryFn` needs to re-read itself. */
const documents = new WeakMap<QueryClient, Map<string, number>>();

/** Remembers the document of a table (the frame query does it on every read). */
export function noteDocumentOf(client: QueryClient, at: SliceAddress, documentId: number): void {
  let byTable = documents.get(client);
  if (byTable === undefined) documents.set(client, (byTable = new Map()));
  byTable.set(addressId(at), documentId);
}

/**
 * Creates the page entry WITH its own `queryFn` and writes it. Pages are written by the loader, but a page entry is a query like
 * any other: an explicit `refetchQueries` / `invalidateQueries({ refetchType: 'all' })` over the table prefix re-reads it by
 * itself (by position for a natural page, by key for rows read by key), not fails on a missing `queryFn`.
 */
function writePage(client: QueryClient, at: SliceAddress, queryKey: readonly unknown[], page: SlicePage): void {
  const cache = client.getQueryCache();
  if (cache.find({ queryKey, exact: true }) === undefined) {
    cache.build(client, { queryKey, queryFn: ({ signal }) => rereadPage(client, at, queryKey, signal), structuralSharing: false });
  }
  client.setQueryData(queryKey, page);
}

async function rereadPage(client: QueryClient, at: SliceAddress, queryKey: readonly unknown[], signal: AbortSignal): Promise<SlicePage> {
  const current = client.getQueryData<SlicePage>(queryKey);
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  const documentId = documents.get(client)?.get(addressId(at));
  if (current === undefined || frame === undefined || documentId === undefined) throw new Error('page: nothing to re-read against');
  const token = queryKey[4] as string;
  const dto =
    token === KeyedView
      ? await fetchRowsByKeys(documentId, at.tableInstanceId, current.slice.rows.map((row) => row.rowKey))
      : await fetchRowsPage(documentId, at.tableInstanceId, current.from, frame.pageRows, token, signal);
  // Another order now: the frame learns it (R7); this entry keeps its rows until the loader drops it with the old token.
  if (token !== KeyedView && (dto.rowsetChanged === true || dto.rowsetToken !== token)) {
    syncFrame(client, at, dto);
    return current;
  }

  return pageOf(frame, dto);
}

export function writeCountOf(client: QueryClient, at: SliceAddress): number {
  return writes.get(client)?.get(addressId(at)) ?? 0;
}

function noteWrite(client: QueryClient, at: SliceAddress): void {
  let byTable = writes.get(client);
  if (byTable === undefined) writes.set(client, (byTable = new Map()));
  byTable.set(addressId(at), (byTable.get(addressId(at)) ?? 0) + 1);
}

/** Last use of a page entry (`queryHash` → tick): the LRU order, not the write order. */
const lastUsed = new WeakMap<QueryClient, Map<string, number>>();
let tick = 0;

function touch(client: QueryClient, query: Query): void {
  let used = lastUsed.get(client);
  if (used === undefined) lastUsed.set(client, (used = new Map()));
  used.set(query.queryHash, ++tick);
}

function pagesOf(client: QueryClient, at: SliceAddress, viewToken?: string): Query[] {
  return client.getQueryCache().findAll({
    predicate: (query) => {
      const address = sliceAddressOf(query.queryKey);
      return (
        address?.tableInstanceId === at.tableInstanceId &&
        address.periodKey === at.periodKey &&
        slicePartOf(query.queryKey) === 'page' &&
        (viewToken === undefined || query.queryKey[4] === viewToken)
      );
    },
  });
}

/** Marks pages as used (the visible ones on every viewport change), so the LRU keeps them. */
export function touchPages(client: QueryClient, at: SliceAddress, viewToken: string, numbers: Iterable<number>): void {
  for (const n of numbers) {
    const query = client.getQueryCache().find({ queryKey: queryKeys.slices.page(at.tableInstanceId, at.periodKey, viewToken, n), exact: true });
    if (query !== undefined) touch(client, query);
  }
}

/**
 * Seeds frame + the open response's rows (one request). Rows are cut into `frame.pageRows` pages; a short last piece is kept
 * for display but is not `complete`, so the loader reads that page in full.
 */
export function storeOpened(client: QueryClient, at: SliceAddress, frame: SliceFrame, page: SlicePage | null): void {
  client.setQueryData(queryKeys.slices.frame(at.tableInstanceId, at.periodKey), frame);
  noteWrite(client, at);
  // R7: pages of another order are of no use against this frame (positions moved).
  for (const old of pagesOf(client, at)) {
    const token = old.queryKey[4];
    if (token !== frame.rowsetToken && token !== KeyedView) client.removeQueries({ queryKey: old.queryKey, exact: true });
  }
  if (page === null) return;
  const rows = page.slice.rows;
  const numbers: number[] = [];
  for (let from = 0, n = 0; from < rows.length; from += frame.pageRows, n += 1) {
    const part = rows.slice(from, from + frame.pageRows);
    writePage(client, at, queryKeys.slices.page(at.tableInstanceId, at.periodKey, frame.rowsetToken, n), {
      ...page,
      from,
      slice: { ...page.slice, rows: part },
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
  const n = Math.floor(dto.from / frame.pageRows);
  writePage(client, at, queryKeys.slices.page(at.tableInstanceId, at.periodKey, dto.rowsetToken, n), page);
  touchPages(client, at, dto.rowsetToken, [n]);
  evict(client, at, dto.rowsetToken);

  return page;
}

/** R7 for any rows response: a changed rowset goes into the frame first and pages of the old order leave the cache. */
function syncFrame(client: QueryClient, at: SliceAddress, dto: CompactRowsPageDto): SliceFrame | undefined {
  const frameKey = queryKeys.slices.frame(at.tableInstanceId, at.periodKey);
  const frame = client.getQueryData<SliceFrame>(frameKey);
  if (frame === undefined) return undefined;
  if (dto.rowsetChanged === true || dto.rowsetToken !== frame.rowsetToken || dto.totalRows !== frame.totalRows) {
    client.setQueryData<SliceFrame>(frameKey, { ...frame, totalRows: dto.totalRows, rowsetToken: dto.rowsetToken });
    noteWrite(client, at);
    for (const old of pagesOf(client, at)) {
      if (old.queryKey[4] !== dto.rowsetToken && old.queryKey[4] !== KeyedView) client.removeQueries({ queryKey: old.queryKey, exact: true });
    }
  }

  return frame;
}

/** Keeps the `PageLru` most recently used pages of the view; the view state (`'view'`) is never touched here (R4). */
function evict(client: QueryClient, at: SliceAddress, viewToken: string): void {
  const used = lastUsed.get(client);
  const pages = pagesOf(client, at, viewToken).sort((a, b) => (used?.get(b.queryHash) ?? 0) - (used?.get(a.queryHash) ?? 0));
  for (const query of pages.slice(PageLru)) {
    used?.delete(query.queryHash);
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

/**
 * A write into a page that does not make it fresh: a page marked stale (recalculation, R6) stays stale after an own edit lands in
 * it, so the loader still re-reads its other rows.
 */
function writeKeepingStale(client: QueryClient, query: Query, page: SlicePage): void {
  const stale = query.state.isInvalidated;
  client.setQueryData<SlicePage>(query.queryKey, page);
  if (stale) void client.invalidateQueries({ queryKey: query.queryKey, exact: true, refetchType: 'none' });
}

/** Stores rows read by key (`POST …/rows/by-keys`) as an entry of `KeyedView`; `null` - no frame to expand them against. */
export function storeKeyedRows(client: QueryClient, at: SliceAddress, dto: CompactRowsPageDto): SlicePage | null {
  const frame = syncFrame(client, at, dto);
  if (frame === undefined) return null;
  const page = pageOf(frame, dto);
  // The same rows in loaded pages take the fresh copy too (version, values): one row, one truth in the cache.
  const fresh = new Map(page.slice.rows.map((row) => [row.rowKey, row]));
  for (const query of pagesOf(client, at)) {
    const held = query.state.data as SlicePage | undefined;
    if (held === undefined || !held.slice.rows.some((row) => fresh.has(row.rowKey))) continue;
    const rows = held.slice.rows.map((row) => fresh.get(row.rowKey) ?? row);
    writeKeepingStale(client, query, { ...held, slice: { ...held.slice, rows } });
  }
  const n = (keyedSeq += 1);
  writePage(client, at, queryKeys.slices.page(at.tableInstanceId, at.periodKey, KeyedView, n), page);
  touchPages(client, at, KeyedView, [n]);
  evict(client, at, KeyedView);

  return page;
}

let keyedSeq = 0;

/** Every page entry of the table (all views, by-key rows too) becomes stale without a request: the next read takes fresh rows. */
export function markPagesStale(client: QueryClient, at: SliceAddress): Promise<void> {
  return client.invalidateQueries({
    predicate: (query) => {
      const address = sliceAddressOf(query.queryKey);
      return address?.tableInstanceId === at.tableInstanceId && address.periodKey === at.periodKey && slicePartOf(query.queryKey) === 'page';
    },
    refetchType: 'none',
  });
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
  rowKeys: ReadonlySet<string>,
  update: (slice: TableSliceDto) => TableSliceDto,
): number {
  let changed = 0;
  for (const query of pagesOf(client, at)) {
    const page = query.state.data as SlicePage | undefined;
    if (page === undefined || !page.slice.rows.some((row) => rowKeys.has(row.rowKey))) continue;
    const slice = update(page.slice);
    if (slice === page.slice) continue;
    writeKeepingStale(client, query, { ...page, slice });
    changed += 1;
  }
  if (changed > 0) noteWrite(client, at);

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
