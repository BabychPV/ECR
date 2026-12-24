import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { CompactRowsPageDto } from '@/api/types';
import type { QueryView } from './usePagedSlice';
import { KeyedView, evict, syncFrame, touchPages, updatePagesWithRows, writeCountOf, writePage, type SliceAddress } from './pageCache';
import { notedRows, pageOf } from './pageFetch';

let keyedSeq = 0;

export function askRows(documentId: number, at: SliceAddress, rowKeys: readonly string[], signal: AbortSignal | null = null): Promise<CompactRowsPageDto> {
  return notedRows(() => apiFetch<CompactRowsPageDto>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/rows/by-keys`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ rowKeys }),
    signal,
  }));
}

/**
 * Page `n` of a server query's view: the rows of its frozen order, read by key. A key without a row in the answer is gone (deleted
 * by someone): it leaves the order. `'again'` - an own write raced the read (G1-01, as for a page by position).
 */
export async function readViewPage(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  view: QueryView,
  n: number,
  pageRows: number,
  signal: AbortSignal,
): Promise<'again' | undefined> {
  const keys = view.order.slice(n * pageRows, (n + 1) * pageRows);
  const before = writeCountOf(client, at);
  const dto = await askRows(documentId, at, keys, signal);
  if (signal.aborted) return undefined;
  if (writeCountOf(client, at) !== before) return 'again';
  const frame = syncFrame(client, at, dto);
  if (frame === undefined) return undefined;
  const page = pageOf(frame, dto);
  const fresh = new Map(page.slice.rows.map((row) => [row.rowKey, row]));
  updatePagesWithRows(client, at, fresh, (slice) => ({ ...slice, rows: slice.rows.map((row) => fresh.get(row.rowKey) ?? row) }), false);
  writePage(client, queryKeys.slices.page(at.tableInstanceId, at.periodKey, view.token, n), { ...page, from: n * pageRows });
  touchPages(client, at, view.token, [n]);
  evict(client, at, view.token);
  const gone = keys.filter((rowKey) => !fresh.has(rowKey));
  if (gone.length > 0) view.onGone(gone);

  return undefined;
}

/** How often a read overtaken by own saves is made again before it counts as failed. */
const ReadAttempts = 4;

/**
 * An answer no own write has overtaken (G1-01, as for the pages of the loader): one of before the write would put the old value and row
 * version back into the loaded pages, and the next edit of the row would be refused as somebody else's.
 */
export async function settledRead(client: QueryClient, at: SliceAddress, ask: () => Promise<CompactRowsPageDto>): Promise<CompactRowsPageDto> {
  for (let attempt = 1; attempt <= ReadAttempts; attempt += 1) {
    const before = writeCountOf(client, at);
    const dto = await ask();
    if (writeCountOf(client, at) === before) return dto;
  }
  throw new Error('The rows were being saved all the time.');
}

/** Stores rows as an entry of `KeyedView`; the same rows in loaded pages take the fresh copy too (version, values). */
export function storeKeyed(client: QueryClient, at: SliceAddress, dto: CompactRowsPageDto): void {
  const frame = syncFrame(client, at, dto);
  if (frame === undefined) return;
  const page = pageOf(frame, dto);
  const fresh = new Map(page.slice.rows.map((row) => [row.rowKey, row]));
  updatePagesWithRows(client, at, fresh, (slice) => ({ ...slice, rows: slice.rows.map((row) => fresh.get(row.rowKey) ?? row) }), false);
  const n = (keyedSeq += 1);
  writePage(client, queryKeys.slices.page(at.tableInstanceId, at.periodKey, KeyedView, n), page);
  touchPages(client, at, KeyedView, [n]);
  evict(client, at, KeyedView);
}

/**
 * `POST …/rows/by-keys` in chunks of `chunk` keys, sequential (`ensureRows` asks only rows that are not loaded or only stale).
 * Each answer is stored as an entry of `KeyedView`; the same rows in loaded pages take the fresh copy too (version, values): one row,
 * one truth in the cache. A read, not a write: the write counter stays. Rows the server does not return do not exist or are not
 * readable. ⛔ Loaded lazily by `ensureRows` (bundle budget of the grid chunk).
 */
export async function readRowsByKeys(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  wanted: readonly string[],
  chunk: number,
): Promise<void> {
  for (let i = 0; i < wanted.length; i += chunk) {
    const dto = await settledRead(client, at, () => askRows(documentId, at, wanted.slice(i, i + chunk)));
    storeKeyed(client, at, dto);
  }
}
