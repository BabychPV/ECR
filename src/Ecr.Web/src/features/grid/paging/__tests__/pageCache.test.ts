import { describe, expect, it } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellsRequest, PatchCellsResponse } from '@/api/types';
import { applyPatchToSlice } from '../../sliceApply';
import { findLoadedRow, invalidateUnsettled, loadedPages, PageLru, storeOpened, storePage, touchPages, updatePagesWithRows } from '../pageCache';
import { pageOf, type SliceFrame } from '../pageFetch';
import { composeSlice, isPlaceholderRow } from '../pagedSource';
import { mergeHatch, viewStateOf } from '../viewState';
import { At, client, frameOf, pageDto } from './paging.fixtures';

const shown = (c: ReturnType<typeof client>, token = 't1') => {
  const frame = c.getQueryData<SliceFrame>(queryKeys.slices.frame(At.tableInstanceId, At.periodKey))!;
  const pages = new Map([...loadedPages(c, At, token)].map(([n, entry]) => [n, entry.page]));
  return composeSlice(frame, pages);
};

describe('paging cache (DESIGN-doc-server-paging §6)', () => {
  it('open seeds frame + page 0; the source is full-length with shared placeholders', () => {
    const c = client();
    const frame = frameOf(1000, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 1000)));

    const slice = shown(c);
    expect(slice.rows).toHaveLength(1000);
    expect(slice.rows[99]?.rowKey).toBe('r99');
    expect(isPlaceholderRow(slice.rows[100])).toBe(true);
    expect(slice.rows[100]).toBe(slice.rows[999]);
  });

  it('open rows are cut into pageRows pages; a short last piece is shown but not complete', () => {
    const c = client();
    const frame = frameOf(1000, 40);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 1000)));

    const pages = loadedPages(c, At, 't1');
    expect([...pages].map(([n, e]) => [n, e.page.from, e.complete])).toEqual([
      [0, 0, true],
      [1, 40, true],
      [2, 80, false],
    ]);
    expect(shown(c).rows[99]?.rowKey).toBe('r99');
  });

  it('R7: a page with rowsetChanged writes totalRows/rowsetToken into the frame first and drops old-token pages', () => {
    const c = client();
    const frame = frameOf(300, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 300)));
    storePage(c, At, pageDto(100, 100, 300));

    storePage(c, At, pageDto(200, 100, 301, { token: 't2', changed: true }));

    const now = c.getQueryData<SliceFrame>(queryKeys.slices.frame(At.tableInstanceId, At.periodKey))!;
    expect(now).toMatchObject({ totalRows: 301, rowsetToken: 't2' });
    expect([...loadedPages(c, At, 't1').keys()]).toEqual([]);
    expect([...loadedPages(c, At, 't2').keys()]).toEqual([2]);
  });

  it('AC-D: scrolling during a recalculation that changed the rowset loses and duplicates no row', () => {
    const c = client();
    const frame = frameOf(300, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 300)));
    storePage(c, At, pageDto(100, 100, 300));
    // The recalculation inserted a row at position 150 while the user scrolled down.
    const keys = Array.from({ length: 301 }, (_, i) => (i < 150 ? `r${String(i)}` : i === 150 ? 'new' : `r${String(i - 1)}`));
    storePage(c, At, pageDto(200, 100, 301, { token: 't2', changed: true, keys }));
    for (const from of [0, 100, 300]) storePage(c, At, pageDto(from, 100, 301, { token: 't2', keys }));

    const rows = shown(c, 't2').rows;
    expect(rows).toHaveLength(301);
    expect(rows.some(isPlaceholderRow)).toBe(false);
    expect(new Set(rows.map((row) => row.rowKey)).size).toBe(301);
    expect(rows.map((row) => row.rowKey)).toEqual(keys);
  });

  it(`keeps the ${String(PageLru)} most recently used pages; visible pages touched on scroll survive`, () => {
    const c = client();
    const frame = frameOf(100 * 20, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 2000)));
    for (let n = 1; n < 20; n += 1) {
      touchPages(c, At, 't1', [0]);
      storePage(c, At, pageDto(n * 100, 100, 2000));
    }

    const kept = [...loadedPages(c, At, 't1').keys()].sort((a, b) => a - b);
    expect(kept).toHaveLength(PageLru);
    expect(kept).toContain(0);
    expect(kept).toContain(19);
    expect(kept).not.toContain(1);
  });

  it('AC-D (R4): the #1434 hatch survives LRU eviction - edit out of filter, scroll 13+ pages away and back', () => {
    const c = client();
    const frame = frameOf(100 * 20, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 2000)));
    mergeHatch(c, At, 'q1', new Map([['r5', false]]));

    for (let n = 1; n <= 13; n += 1) storePage(c, At, pageDto(n * 100, 100, 2000));
    expect(loadedPages(c, At, 't1').has(0)).toBe(false);
    storePage(c, At, pageDto(0, 100, 2000));

    expect(findLoadedRow(c, At, 'r5')).toBeDefined();
    expect(viewStateOf(c, At, 'q1').hatch.has('r5')).toBe(true);
    // The row matches again after the next edit: the mark goes.
    mergeHatch(c, At, 'q1', new Map([['r5', true]]));
    expect(viewStateOf(c, At, 'q1').hatch.size).toBe(0);
  });

  it('AC-D: an edit / paste / fill across a page boundary updates both pages by rowKey', () => {
    const c = client();
    const frame = frameOf(300, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 300)));
    storePage(c, At, pageDto(100, 100, 300));
    const request = {
      tableInstanceId: At.tableInstanceId,
      rows: ['r98', 'r99', 'r100', 'r101'].map((rowKey) => ({ rowKey, baseVersion: 'x', cells: [{ columnCode: 'amount', value: '42', isEmpty: false }] })),
    } as unknown as PatchCellsRequest;
    const response = { appliedCells: 4, rowVersions: { r98: 'n98', r99: 'n99', r100: 'n100', r101: 'n101' } } as unknown as PatchCellsResponse;

    const changed = updatePagesWithRows(c, At, new Set(request.rows.map((row) => row.rowKey)), (slice) => applyPatchToSlice(slice, request, response));

    expect(changed).toBe(2);
    const rows = shown(c).rows;
    expect(rows.slice(98, 102).map((row) => [row.rowKey, row.cells.amount, row.rowVersion])).toEqual([
      ['r98', '42', 'n98'],
      ['r99', '42', 'n99'],
      ['r100', '42', 'n100'],
      ['r101', '42', 'n101'],
    ]);
    expect(rows[97]?.cells.amount).toBe('97');
    expect(rows[102]?.cells.amount).toBe('102');
  });

  it('AC-D (R6): after settle the non-settled cached pages are stale without a request; scroll-back shows new values', async () => {
    const c = client();
    const frame = frameOf(1000, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 1000)));
    storePage(c, At, pageDto(300, 100, 1000));
    let requests = 0;
    c.getQueryCache().subscribe((event) => {
      if (event.type === 'updated' && event.action.type === 'fetch') requests += 1;
    });

    // Recalculation x10: settle brought only the visible page 0.
    storePage(c, At, pageDto(0, 100, 1000, { scale: 10 }));
    const settled = c.getQueryCache().find({ queryKey: queryKeys.slices.page(At.tableInstanceId, At.periodKey, 't1', 0), exact: true })!;
    await invalidateUnsettled(c, At, new Set([settled.queryHash]));

    expect(requests).toBe(0);
    expect(loadedPages(c, At, 't1').get(0)?.stale).toBe(false);
    expect(loadedPages(c, At, 't1').get(3)?.stale).toBe(true);

    // Scroll back to page 3: a stale page counts as not loaded, so it is read again.
    const page3 = await c.fetchQuery({
      queryKey: queryKeys.slices.page(At.tableInstanceId, At.periodKey, 't1', 3),
      queryFn: () => pageOf(frame, pageDto(300, 100, 1000, { scale: 10 })),
      staleTime: Infinity,
    });
    expect(page3.slice.rows[0]?.cells.amount).toBe('3000');
    expect(shown(c).rows[300]?.cells.amount).toBe('3000');
  });
});
