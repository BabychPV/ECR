import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { CompactRowsPageDto } from '@/api/types';
import { KeyedView, evict, syncFrame, touchPages, updatePagesWithRows, writePage, type SliceAddress } from './pageCache';
import { base, pageOf } from './pageFetch';

let keyedSeq = 0;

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
    const dto = await apiFetch<CompactRowsPageDto>(`${base(documentId, at.tableInstanceId)}/rows/by-keys`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ rowKeys: wanted.slice(i, i + chunk) }),
    });
    const frame = syncFrame(client, at, dto);
    if (frame === undefined) continue;
    const page = pageOf(frame, dto);
    const fresh = new Map(page.slice.rows.map((row) => [row.rowKey, row]));
    updatePagesWithRows(client, at, fresh, (slice) => ({ ...slice, rows: slice.rows.map((row) => fresh.get(row.rowKey) ?? row) }), false);
    const n = (keyedSeq += 1);
    writePage(client, queryKeys.slices.page(at.tableInstanceId, at.periodKey, KeyedView, n), page);
    touchPages(client, at, KeyedView, [n]);
    evict(client, at, KeyedView);
  }
}
