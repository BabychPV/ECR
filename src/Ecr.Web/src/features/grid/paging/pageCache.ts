import type { Query, QueryClient } from '@tanstack/react-query';
import { queryKeys, sliceAddressOf, slicePartOf } from '@/api/queryKeys';
import type { RowDto, TableSliceDto } from '@/api/types';
import { pageOf, type CompactRowsPageDto, type SliceFrame, type SlicePage } from './pageFetch';

/** Pages kept per view (DESIGN §1): the rest leave the cache, least recently used first. */
export const PageLru = 12;

export interface SliceAddress {
  readonly tableInstanceId: number;
  readonly periodKey: number;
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
  if (page === null) return;
  const rows = page.slice.rows;
  const numbers: number[] = [];
  for (let from = 0, n = 0; from < rows.length; from += frame.pageRows, n += 1) {
    const part = rows.slice(from, from + frame.pageRows);
    client.setQueryData<SlicePage>(queryKeys.slices.page(at.tableInstanceId, at.periodKey, frame.rowsetToken, n), {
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
  const frameKey = queryKeys.slices.frame(at.tableInstanceId, at.periodKey);
  const frame = client.getQueryData<SliceFrame>(frameKey);
  if (frame === undefined) return null;
  if (dto.rowsetChanged === true || dto.rowsetToken !== frame.rowsetToken || dto.totalRows !== frame.totalRows) {
    client.setQueryData<SliceFrame>(frameKey, { ...frame, totalRows: dto.totalRows, rowsetToken: dto.rowsetToken });
    for (const old of pagesOf(client, at)) if (old.queryKey[4] !== dto.rowsetToken) client.removeQueries({ queryKey: old.queryKey, exact: true });
  }
  const page = pageOf(frame, dto);
  const n = Math.floor(dto.from / frame.pageRows);
  client.setQueryData(queryKeys.slices.page(at.tableInstanceId, at.periodKey, dto.rowsetToken, n), page);
  touchPages(client, at, dto.rowsetToken, [n]);
  evict(client, at, dto.rowsetToken);

  return page;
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
    out.set(query.queryKey[5] as number, { page, stale: query.state.isInvalidated, complete: page.slice.rows.length >= expected });
  }

  return out;
}

/** The loaded row by `rowKey` (any page of any view); `undefined` - not loaded, read it with `by-keys`. */
export function findLoadedRow(client: QueryClient, at: SliceAddress, rowKey: string): { row: RowDto; page: SlicePage } | undefined {
  for (const query of pagesOf(client, at)) {
    const page = query.state.data as SlicePage | undefined;
    const row = page?.slice.rows.find((candidate) => candidate.rowKey === rowKey);
    if (page !== undefined && row !== undefined) return { row, page };
  }

  return undefined;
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
    client.setQueryData<SlicePage>(query.queryKey, { ...page, slice });
    changed += 1;
  }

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
