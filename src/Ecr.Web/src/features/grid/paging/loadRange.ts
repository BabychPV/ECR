import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { RowDto, TableSliceDto } from '@/api/types';
import { readRowsByKeys, storeKeyed } from './byKeys';
import { loadedSliceOf, MaxRowsPerRequest, type SliceAddress } from './pageCache';
import { fetchRowsPage, type SliceFrame } from './pageFetch';
import { isPlaceholderRow } from './pagedSource';

/**
 * DESIGN-doc-server-paging §3 «materialize before writing»: the shown rows `[first, last]` as a slice without placeholders, so a paste
 * lands whole. Positions of the natural order by `rows?from&count` (≤ `maxRows` a call), of a query view by its keys. The rows stay in
 * the cache as rows read by key - outside the page LRU of the order on the screen - and the save takes its versions from there.
 *
 * ⛔ Rejects when a row cannot be read or the order changed under the positions: then the paste is refused, never moved to other rows.
 */
export async function loadRange(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  shown: TableSliceDto,
  order: readonly string[] | null,
  first: number,
  last: number,
): Promise<TableSliceDto> {
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (frame === undefined) throw new Error('The table is not open.');
  const chunk = frame.maxRows ?? MaxRowsPerRequest;
  const missing: number[] = [];
  for (let i = first; i <= last; i += 1) if (isPlaceholderRow(shown.rows[i])) missing.push(i);

  const keys = new Map<number, string>();
  if (order !== null) {
    for (const i of missing) keys.set(i, order[i] ?? '');
    await readRowsByKeys(client, documentId, at, [...keys.values()], chunk);
  } else {
    const from = missing[0] ?? first;
    const to = missing.at(-1) ?? last;
    for (let start = from; start <= to; start += chunk) {
      const dto = await fetchRowsPage(documentId, at.tableInstanceId, start, Math.min(chunk, to - start + 1), frame.rowsetToken);
      if (dto.rowsetChanged || dto.rowsetToken !== frame.rowsetToken) throw new Error('The order of the rows has changed.');
      storeKeyed(client, at, dto);
      dto.page.rows.forEach((row, i) => keys.set(start + i, row.k));
    }
  }

  const table = loadedSliceOf(client, at);
  const byKey = new Map<string, RowDto>(table?.rows.map((row) => [row.rowKey, row]));
  const rows = [...shown.rows];
  for (const i of missing) {
    const row = byKey.get(keys.get(i) ?? '');
    if (row === undefined) throw new Error('A row could not be read.');
    rows[i] = row;
  }

  return { ...shown, ...table, rows };
}
