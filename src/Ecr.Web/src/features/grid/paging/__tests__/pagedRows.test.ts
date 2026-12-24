import { afterEach, describe, expect, it, vi } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellsRequest, PatchCellsResponse } from '@/api/types';
import { compactSlice } from '../../sliceFetch';
import { applyPatchToSlice } from '../../sliceApply';
import { findLoadedRow, KeyedView, loadedPages, storeOpened, storePage, updatePagesWithRows, writeCountOf } from '../pageCache';
import { pageOf, type SliceFrame } from '../pageFetch';
import { ensureRows, frameQueryOptions, loadedSliceOf, MaxRowsPerRequest, missingRowKeys, sliceForRows } from '../pagedRows';
import { rowPositionIn } from '../pagedSource';
import { At, client, frameOf, pageDto } from './paging.fixtures';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

afterEach(() => apiFetch.mockReset());

/** `POST …/rows/by-keys` answering every asked key that exists in a `total`-row table (`r0…`). */
function byKeysServer(total: number, scale = 1) {
  apiFetch.mockImplementation(async (url: string, init?: { body?: string }) => {
    if (!url.endsWith('/rows/by-keys')) throw new Error(`unexpected ${url}`);
    const keys = (JSON.parse(init?.body ?? '{}') as { rowKeys: string[] }).rowKeys;
    const rows = keys
      .map((k) => Number(k.slice(1)))
      .filter((i) => i >= 0 && i < total)
      .map((i) => ({ k: `r${String(i)}`, v: `w${String(i)}`, c: [0, String(i * scale)], t: 'Data' }));
    return { from: null, page: { slice: { columns: [], rows: [] }, cellColumns: ['amount'], rows }, totalRows: total, rowsetToken: 't1', rowsetChanged: false };
  });
}

const asked = () => apiFetch.mock.calls.map(([, init]) => (JSON.parse((init as { body: string }).body) as { rowKeys: string[] }).rowKeys);

describe('rows by key before a write (DESIGN §3, R2)', () => {
  it('reads only rows that are not loaded or only stale; loaded fresh rows cost no request', async () => {
    const c = client();
    const frame = frameOf(1000, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 1000)));
    byKeysServer(1000);

    await ensureRows(c, 1, At, ['r5', 'r10']);
    expect(apiFetch).not.toHaveBeenCalled();
    expect(missingRowKeys(c, At, ['r5', 'r700'])).toEqual(['r700']);

    await ensureRows(c, 1, At, ['r5', 'r700', 'r701']);
    expect(asked()).toEqual([['r700', 'r701']]);
    expect(findLoadedRow(c, At, 'r700', true)?.row.rowVersion).toBe('w700');

    // A recalculation marked page 0 stale: its rows are read again before a write.
    await c.invalidateQueries({ queryKey: queryKeys.slices.page(At.tableInstanceId, At.periodKey, 't1', 0), refetchType: 'none' });
    await ensureRows(c, 1, At, ['r5']);
    expect(asked().at(-1)).toEqual(['r5']);
  });

  it(`more than ${String(MaxRowsPerRequest)} keys go in sequential chunks`, async () => {
    const c = client();
    const frame = frameOf(10_000, 100);
    storeOpened(c, At, frame, null);
    byKeysServer(10_000);

    await ensureRows(c, 1, At, Array.from({ length: MaxRowsPerRequest + 5 }, (_, i) => `r${String(i + 100)}`));

    expect(asked().map((keys) => keys.length)).toEqual([MaxRowsPerRequest, 5]);
  });

  it('fresh: restore reads every named row from the server even when loaded, and loaded copies take the new version', async () => {
    const c = client();
    const frame = frameOf(300, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 300)));
    byKeysServer(300, 10);

    await ensureRows(c, 1, At, ['r3'], { fresh: true });

    expect(asked()).toEqual([['r3']]);
    const page0 = loadedPages(c, At, 't1').get(0)?.page;
    expect(page0?.slice.rows[3]).toMatchObject({ rowKey: 'r3', rowVersion: 'w3', cells: { amount: '30' } });
  });

  it('sliceForRows is synchronous when every row is loaded (AN-104: in-flight registration in the same tick)', () => {
    const c = client();
    const frame = frameOf(300, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 300)));

    const slice = sliceForRows(c, 1, At, ['r1', 'r2']);

    expect(slice).not.toBeInstanceOf(Promise);
    expect(apiFetch).not.toHaveBeenCalled();
  });

  it('loadedSliceOf: frame + loaded pages in order + rows read by key; positions known only for page rows', async () => {
    const c = client();
    const frame = frameOf(1000, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 1000)));
    storePage(c, At, pageDto(500, 100, 1000));
    byKeysServer(1000);
    await ensureRows(c, 1, At, ['r900']);

    const slice = loadedSliceOf(c, At);

    expect(slice?.rows).toHaveLength(201);
    expect(slice?.rows[100]?.rowKey).toBe('r500');
    expect(rowPositionIn(slice, 'r550')).toBe(550);
    expect(rowPositionIn(slice, 'r900')).toBe(-1);
    expect(slice?.rows.some((row) => row.rowKey === 'r900')).toBe(true);
    expect(rowPositionIn(slice, 'r300')).toBe(-1);
  });

  it('an own write into a stale page keeps it stale (its other rows still need the re-read)', async () => {
    const c = client();
    const frame = frameOf(300, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 300)));
    await c.invalidateQueries({ queryKey: queryKeys.slices.page(At.tableInstanceId, At.periodKey, 't1', 0), refetchType: 'none' });
    const before = writeCountOf(c, At);
    const request = { tableInstanceId: At.tableInstanceId, rows: [{ rowKey: 'r1', baseVersion: 'v1', cells: [{ columnCode: 'amount', value: '7', isEmpty: false }] }] } as unknown as PatchCellsRequest;
    const response = { appliedCells: 1, rowVersions: { r1: 'n1' } } as unknown as PatchCellsResponse;

    updatePagesWithRows(c, At, new Set(['r1']), (slice) => applyPatchToSlice(slice, request, response));

    expect(loadedPages(c, At, 't1').get(0)).toMatchObject({ stale: true });
    expect(loadedPages(c, At, 't1').get(0)?.page.slice.rows[1]?.rowVersion).toBe('n1');
    expect(writeCountOf(c, At)).toBe(before + 1);
  });

  it('rows read by key live in their own view: never shown as a position, never evicting natural pages', async () => {
    const c = client();
    const frame = frameOf(1000, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 1000)));
    byKeysServer(1000);
    await ensureRows(c, 1, At, ['r999']);

    expect([...loadedPages(c, At, 't1').keys()]).toEqual([0]);
    expect(loadedPages(c, At, KeyedView).size).toBe(1);
  });
});

describe('frame query (DESIGN §6: open = frame + page 0; frame alone = rows=0)', () => {
  function frameServer(total: number, pageRows: number) {
    apiFetch.mockImplementation(async (url: string) => {
      const rows = Number(/rows=(\d+)/.exec(url)?.[1] ?? '0');
      const slice = {
        tableInstanceId: At.tableInstanceId,
        periodKey: At.periodKey,
        columns: [{ id: 1, code: 'amount' }],
        rows: Array.from({ length: Math.min(rows, total) }, (_, i) => ({ rowKey: `r${String(i)}`, rowVersion: 'v', rowKind: 'Data', cells: { amount: String(i) } })),
        cellPermissions: {},
        cellConfirmations: {},
      };
      return { ...compactSlice(slice as never), totalRows: total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows } };
    });
  }
  const urls = () => apiFetch.mock.calls.map(([url]) => String(url));

  it('first read opens (rows=OpenRows); a re-read of a table bigger than a page asks the frame alone and marks pages stale', async () => {
    const c = client();
    frameServer(1000, 100);
    const options = frameQueryOptions(c, 1, At);

    await c.fetchQuery(options);
    expect(urls()).toEqual([expect.stringContaining('/tables/7/compact?rows=100')]);
    expect(loadedPages(c, At, 't1').get(0)).toMatchObject({ stale: false, complete: true });

    await c.fetchQuery({ ...options, staleTime: 0 });
    expect(urls()[1]).toContain('/tables/7/compact?rows=0');
    expect(loadedPages(c, At, 't1').get(0)).toMatchObject({ stale: true });
    expect(c.getQueryData<SliceFrame>(queryKeys.slices.frame(At.tableInstanceId, At.periodKey))?.totalRows).toBe(1000);
  });

  it('a re-read of a table that fits in one page is still ONE request (the open), and its page is fresh', async () => {
    const c = client();
    frameServer(40, 100);
    const options = frameQueryOptions(c, 1, At);

    await c.fetchQuery(options);
    await c.fetchQuery({ ...options, staleTime: 0 });

    expect(urls()).toHaveLength(2);
    expect(urls()[1]).toContain('/compact?rows=100');
    expect(loadedPages(c, At, 't1').get(0)).toMatchObject({ stale: false, complete: true });
  });

  it('a full-form response (old route stubs) is the whole table in one complete page', async () => {
    const c = client();
    apiFetch.mockResolvedValue({
      tableInstanceId: At.tableInstanceId,
      periodKey: At.periodKey,
      columns: [],
      rows: [{ rowKey: 'a', rowVersion: 'v', rowKind: 'Data', cells: {} }],
      cellPermissions: {},
      cellConfirmations: {},
    });

    const frame = await c.fetchQuery(frameQueryOptions(c, 1, At));

    expect(frame).toMatchObject({ totalRows: 1, pageRows: 100 });
    expect(loadedPages(c, At, frame.rowsetToken).get(0)).toMatchObject({ complete: true });
  });
});
