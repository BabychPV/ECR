import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import {
  KeyedView,
  findLoadedRow,
  loadedPages,
  markPagesStale,
  pageEntriesOf,
  storeKeyedRows,
  storeOpened,
  writeCountOf,
  type SliceAddress,
} from './pageCache';
import { fetchOpen, fetchRowsByKeys, type SliceFrame } from './pageFetch';
import { mergeLoaded } from './pagedSource';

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
    queryFn: async ({ signal }: { signal?: AbortSignal }): Promise<SliceFrame> => {
      const cached = client.getQueryData<SliceFrame>(queryKey);
      const rows = cached === undefined ? OpenRows : cached.totalRows <= cached.pageRows ? cached.pageRows : 0;
      const before = writeCountOf(client, at);
      const opened = await fetchOpen(documentId, at.tableInstanceId, rows, signal);
      // ⛔ G1-01: a read cancelled by an own write (`applyPatchLocally` re-reads with `refetchType: 'all'`) writes NOTHING - its
      // response may predate the write; the restarted read stores. A write that landed meanwhile without cancelling it (colour,
      // by-key rows): the frame is stored, its rows are not - the pages are only marked stale and re-read.
      if (signal?.aborted === true) return opened.frame;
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
  for (let i = 0; i < wanted.length; i += chunk) {
    const dto = await fetchRowsByKeys(documentId, at.tableInstanceId, wanted.slice(i, i + chunk));
    storeKeyedRows(client, at, dto);
  }
}

/**
 * What used to be `getQueryData(slices.one(…))` for everything but display: the frame + every LOADED row (pages of the natural
 * order, then rows read by key). `undefined` - the table was never read. ⛔ Not the full table: a row that is not loaded is
 * absent here, exactly as it was absent before the slice arrived - call `ensureRows` first where a row must be known.
 */
export function loadedSliceOf(client: QueryClient, at: SliceAddress): TableSliceDto | undefined {
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (frame === undefined) return undefined;
  const ordered = [...loadedPages(client, at, frame.rowsetToken).values()].map((entry) => entry.page);
  const keyed = pageEntriesOf(client, at)
    .filter((entry) => entry.queryKey[4] === KeyedView)
    .map((entry) => entry.page);

  return mergeLoaded(frame, ordered, keyed);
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

  return ensureRows(client, documentId, at, keys).then(
    () => loadedSliceOf(client, at),
    () => loadedSliceOf(client, at),
  );
}
