import { afterEach, describe, expect, it, vi } from 'vitest';
import { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { compactSlice } from '../../sliceFetch';
import { readRange } from '../loadRange';
import { composeSlice, PlaceholderRow } from '../pagedSource';
import type { SliceFrame } from '../pageFetch';

/** The rows of a copy: in portions, in the order that is shown, and never into the cache. */
const At = { tableInstanceId: 1, periodKey: 202609 };
const columns = [{ id: 1, code: 'V', header: 'V', dataType: 'Int', ordinal: 1 }];
const table = (keys: readonly string[]): TableSliceDto =>
  ({ cellConfirmations: {}, cellPermissions: {}, ...At, columns, rows: keys.map((rowKey, i) => ({ rowKey, ordinal: i, rowKind: 'Dynamic', label: null, rowVersion: 'AA==', cells: { V: rowKey }, isOrphaned: false, style: null, defaults: null })) }) as unknown as TableSliceDto;
const shown = (length: number): TableSliceDto => ({ ...table([]), rows: Array.from({ length }, () => PlaceholderRow) });

function stand(answer: (url: string, body: { rowKeys: string[] }) => { readonly keys: readonly string[]; readonly token?: string }): { readonly client: QueryClient; readonly asked: string[] } {
  const client = new QueryClient();
  const frame: SliceFrame = { slice: { ...table([]) }, cellColumns: [], totalRows: 5, rowsetToken: 't1', pageRows: 2, maxRows: 2 };
  client.setQueryData(queryKeys.slices.frame(At.tableInstanceId, At.periodKey), frame);
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    asked.push(String(input));
    const { keys, token = 't1' } = answer(String(input), JSON.parse(String(init?.body ?? '{}')) as { rowKeys: string[] });
    const page = compactSlice(table(keys));

    return Promise.resolve(new Response(JSON.stringify({ from: 0, page: { ...page, slice: { ...page.slice, columns: [] } }, totalRows: 5, rowsetToken: token, rowsetChanged: token !== 't1' }), { status: 200, headers: { 'Content-Type': 'application/json' } }));
  }));

  return { client, asked };
}
afterEach(() => vi.unstubAllGlobals());
const read = (client: QueryClient, order: readonly string[] | null): Promise<string[]> =>
  readRange(client, 1, At, shown(5), order, 0, 4, new AbortController().signal).then((rows) => rows.map((row) => row.rowKey));

describe('readRange', () => {
  it('under a filter or a sort: by the keys of the view, in its order, at most `maxRows` keys a call; the cache holds only the frame', async () => {
    const { client, asked } = stand((_url, { rowKeys }) => ({ keys: [...rowKeys].reverse() }));
    expect(await read(client, ['e', 'a', 'd', 'b', 'c'])).toEqual(['e', 'a', 'd', 'b', 'c']);
    expect(asked).toHaveLength(3);
    expect(client.getQueryCache().getAll()).toHaveLength(1);
  });

  it('a row that is gone, or another order of the rows: nothing is given; the grid learns of the new order', async () => {
    const gone = stand((_url, { rowKeys }) => ({ keys: rowKeys.filter((key) => key !== 'd') }));
    await expect(read(gone.client, ['e', 'a', 'd', 'b', 'c'])).rejects.toThrow();
    const moved = stand(() => ({ keys: ['x', 'y'], token: 't2' }));
    await expect(read(moved.client, null)).rejects.toThrow();
    expect(moved.asked).toHaveLength(1);
    expect(moved.client.getQueryData<SliceFrame>(queryKeys.slices.frame(1, 202609))?.rowsetToken).toBe('t2');
  });

  it('the table was read again after the rows were chosen: the positions are of the old order, nothing is asked or given', async () => {
    const { client, asked } = stand(() => ({ keys: ['x', 'y'], token: 't2' }));
    const key = queryKeys.slices.frame(At.tableInstanceId, At.periodKey);
    const chosen = client.getQueryData<SliceFrame>(key) as SliceFrame;
    const view = composeSlice(chosen, new Map());
    client.setQueryData(key, { ...chosen, rowsetToken: 't2' });
    await expect(readRange(client, 1, At, view, null, 0, 1, new AbortController().signal)).rejects.toThrow();
    expect(asked).toEqual([]);
  });
});
