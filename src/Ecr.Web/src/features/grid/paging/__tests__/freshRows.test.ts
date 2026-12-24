import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { CompactRowsPageDto, TableSliceDto } from '@/api/types';
import { noteSliceRead } from '../../sliceReadTime';
import { readRowsByKeys } from '../byKeys';
import { loadedSliceOf, storeOpened, updatePagesWithRows, writePage } from '../pageCache';
import { queryKeys } from '@/api/queryKeys';
import type { SlicePage } from '../pageFetch';
import { composeView } from '../pagedSource';
import { At, client as newClient, frameOf, pageDto } from './paging.fixtures';

/** One row in several cached pages: its marks come from the read that is the latest, and a read overtaken by an own save is not kept. */
const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

beforeEach(() => apiFetch.mockReset());

const frame = frameOf(4, 2);
const page = (rowKeys: readonly string[], readAt: number, marks: Partial<TableSliceDto> = {}): SlicePage => ({
  from: 0,
  rowsetToken: 't1',
  slice: noteSliceRead(
    { ...frame.slice, rows: rowKeys.map((rowKey) => ({ rowKey, rowVersion: 'v1', cells: { amount: '1' } })), ...marks } as unknown as TableSliceDto,
    readAt,
  ),
});
const marked: Partial<TableSliceDto> = {
  cellPermissions: { 'r0:amount': 'PeriodClosed', 'r1:amount': 'PeriodClosed' },
  calcErrors: { 'r0:amount': 'ECR' } as never,
  outOfWindowCells: ['r0:amount'],
};

describe('marks of a row that is in several pages', () => {
  it('a lock, an error and an out-of-window mark that a later read no longer has are gone; a row of the old page only keeps its own', () => {
    const view = composeView(frame, ['r0', 'r1'], [page(['r0', 'r1'], 100, marked), page(['r0'], 200)]);
    expect(view.cellPermissions).toEqual({ 'r1:amount': 'PeriodClosed' });
    expect(view.calcErrors ?? {}).toEqual({});
    expect(view.outOfWindowCells).toEqual([]);
  });

  it('the slice edits are decided on follows the latest read too, whichever page it came with', () => {
    const c = newClient();
    storeOpened(c, At, frame, page(['r0', 'r1'], 100, marked));
    writePage(c, queryKeys.slices.page(At.tableInstanceId, At.periodKey, 'by-keys', 1), page(['r0'], 200));
    expect(loadedSliceOf(c, At)?.cellPermissions).toEqual({ 'r1:amount': 'PeriodClosed' });
    // The other way round: the page by position is the later one.
    writePage(c, queryKeys.slices.page(At.tableInstanceId, At.periodKey, 't1', 0), page(['r0', 'r1'], 300, marked));
    expect(loadedSliceOf(c, At)?.cellPermissions).toEqual(marked.cellPermissions);
  });
});

describe('rows read by key while an own save lands', () => {
  it('the answer of before the save is not kept: the rows are read again', async () => {
    const c = newClient();
    storeOpened(c, At, frame, page(['r0', 'r1'], 100));
    const answer = (value: string): CompactRowsPageDto => {
      const dto = pageDto(0, 1, 4);
      (dto.page.rows[0] as { v: string; c: unknown[] }).v = `v-${value}`;
      (dto.page.rows[0] as { v: string; c: unknown[] }).c = [0, value];
      return dto;
    };
    const saved = (slice: TableSliceDto): TableSliceDto => ({ ...slice, rows: slice.rows.map((row) => (row.rowKey === 'r0' ? { ...row, rowVersion: 'v-9', cells: { amount: '9' } } : row)) });
    apiFetch.mockImplementationOnce(() => {
      updatePagesWithRows(c, At, new Set(['r0']), saved);
      return Promise.resolve(answer('1'));
    });
    apiFetch.mockImplementation(() => Promise.resolve(answer('9')));

    await readRowsByKeys(c, 1, At, ['r0'], 10);

    const row = loadedSliceOf(c, At)?.rows.find((candidate) => candidate.rowKey === 'r0');
    expect(row?.cells['amount']).toBe('9');
    expect(row?.rowVersion).toBe('v-9');
  });
});
