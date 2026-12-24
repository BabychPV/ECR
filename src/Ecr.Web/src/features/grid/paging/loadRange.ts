import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { CompactRowsPageDto, RowDto, TableSliceDto } from '@/api/types';
import { askRows, settledRead, storeKeyed } from './byKeys';
import { loadedSliceOf, MaxRowsPerRequest, syncFrame, type SliceAddress } from './pageCache';
import { fetchRowsPage, pageOf, type SliceFrame } from './pageFetch';
import { isPlaceholderRow, orderOf } from './pagedSource';

/**
 * Reads the shown rows `[first, last]` that are not loaded: positions of the natural order by `rows?from&count`, of a query view by its keys,
 * in portions of `maxRows` (the limit of the server for one call), one after another. Gives the key of every missing position.
 *
 * ⛔ Rejects when the order changed under the positions: other rows would come.
 */
async function readMissing(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  shown: TableSliceDto,
  order: readonly string[] | null,
  first: number,
  last: number,
  take: (dto: CompactRowsPageDto, frame: SliceFrame) => void,
  signal?: AbortSignal,
): Promise<ReadonlyMap<number, string>> {
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (frame === undefined) throw new Error('The table is not open.');
  // ⛔ The rows were chosen by position in `shown`; the table may have been read again since (the click only started loading this module).
  if (order === null && (orderOf(shown) ?? frame.rowsetToken) !== frame.rowsetToken) throw new Error('The order of the rows has changed.');
  const chunk = frame.maxRows ?? MaxRowsPerRequest;
  const missing: number[] = [];
  for (let i = first; i <= last; i += 1) if (isPlaceholderRow(shown.rows[i])) missing.push(i);

  const keys = new Map<number, string>();
  if (order !== null) {
    for (const i of missing) keys.set(i, order[i] ?? '');
    const wanted = [...keys.values()];
    for (let i = 0; i < wanted.length; i += chunk) take(await settledRead(client, at, () => askRows(documentId, at, wanted.slice(i, i + chunk), signal)), frame);

    return keys;
  }
  const from = missing[0] ?? first;
  const to = missing.at(-1) ?? last;
  for (let start = from; start <= to; start += chunk) {
    const dto = await settledRead(client, at, () => fetchRowsPage(documentId, at.tableInstanceId, start, Math.min(chunk, to - start + 1), frame.rowsetToken, signal));
    if (dto.rowsetChanged || dto.rowsetToken !== frame.rowsetToken) {
      // The grid takes the new order at once (R7), so that the next attempt is made over the rows as they stand now.
      syncFrame(client, at, dto);
      throw new Error('The order of the rows has changed.');
    }
    take(dto, frame);
    dto.page.rows.forEach((row, i) => keys.set(start + i, row.k));
  }

  return keys;
}

/** The shown rows with the missing ones put in their places; rejects when one of them could not be read. */
function filled(shown: TableSliceDto, first: number, last: number, keys: ReadonlyMap<number, string>, byKey: ReadonlyMap<string, RowDto>): RowDto[] {
  return shown.rows.slice(first, last + 1).map((row, i) => {
    if (!isPlaceholderRow(row)) return row;
    const read = byKey.get(keys.get(first + i) ?? '');
    if (read === undefined) throw new Error('A row could not be read.');

    return read;
  });
}

/**
 * DESIGN-doc-server-paging §3 «materialize before writing»: the shown rows `[first, last]` as a slice without placeholders, so a paste
 * lands whole. The rows stay in the cache as rows read by key - outside the page LRU of the order on the screen - and the save takes its
 * versions from there.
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
  const keys = await readMissing(client, documentId, at, shown, order, first, last, (dto) => storeKeyed(client, at, dto));
  const table = loadedSliceOf(client, at);
  const rows = [...shown.rows];
  filled(shown, first, last, keys, new Map(table?.rows.map((row) => [row.rowKey, row]))).forEach((row, i) => { rows[first + i] = row; });

  return { ...shown, ...table, rows };
}

/** The shown rows `[first, last]` for a copy: only read - ⛔ nothing goes into the cache, the rows are the caller's and leave with it. */
export async function readRange(
  client: QueryClient,
  documentId: number,
  at: SliceAddress,
  shown: TableSliceDto,
  order: readonly string[] | null,
  first: number,
  last: number,
  signal: AbortSignal,
): Promise<RowDto[]> {
  const byKey = new Map<string, RowDto>();
  const keys = await readMissing(client, documentId, at, shown, order, first, last, (dto, frame) => {
    for (const row of pageOf(frame, dto).slice.rows) byKey.set(row.rowKey, row);
  }, signal);

  return filled(shown, first, last, keys, byKey);
}
