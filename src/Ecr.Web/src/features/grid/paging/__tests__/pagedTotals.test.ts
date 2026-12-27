import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { QueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { PatchCellsRequest, PatchCellsResponse, TableSliceDto } from '@/api/types';
import { applyPatchLocally } from '../../cellPatchRequest';
import type { SliceFrame } from '../pageFetch';
import { storeOpened } from '../pageCache';
import { createPagedTotals, tableTotals, TotalsRetryMs, TotalsTimeoutMs, type TotalsSource, type TotalsStatus } from '../pagedTotals';
import { At, client as newClient } from './paging.fixtures';

/**
 * DESIGN-doc-server-paging §4: server totals of a long table. A watermark covers an edit exactly once; `null` is asked again with
 * growing pauses and never replaces settled totals; refusals end as `unavailable`, never as 0.
 */
const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

const version = (n: number): string => btoa(String.fromCharCode(0, 0, 0, 0, 0, 0, 0, n));
const column = (code: string, dataType: string) => ({ id: 1, code, dataType, defaultValue: null });
const slice = {
  tableInstanceId: At.tableInstanceId,
  periodKey: At.periodKey,
  columns: [column('QTY', 'Decimal'), column('CALC', 'Calculated'), column('NAME', 'String')],
  rows: [{ rowKey: 'r1', rowVersion: version(5), rowKind: 'Data', cells: { QTY: '10.5', CALC: '21', NAME: 'x' }, defaults: null }],
  cellPermissions: {},
  cellConfirmations: {},
} as unknown as TableSliceDto;
const frame = { slice: { ...slice, rows: [] }, cellColumns: ['QTY', 'CALC', 'NAME'], totalRows: 900, pageRows: 1, rowsetToken: 't1' } as unknown as SliceFrame;
const answer = (watermark: string | null, sum = '100') => ({
  columns: { QTY: { sum, count: 9 }, CALC: { sum: '200', count: 9 } }, watermark, totalRows: 900, rowsetToken: 't1',
});
const refusal = (status: number): EcrApiError => new EcrApiError({ title: 'x', status } as never);
const None = new Map<string, never>();

let client: QueryClient;
let states: TotalsStatus[];
const engine = (source: Partial<TotalsSource> = {}) => createPagedTotals(client, At, { ...tableTotals(1, At), ...source }, (status) => states.push(status));
const tick = (ms: number) => vi.advanceTimersByTimeAsync(ms);

beforeEach(() => {
  vi.useFakeTimers();
  apiFetch.mockReset();
  client = newClient();
  states = [];
  storeOpened(client, At, frame, { from: 0, rowsetToken: 't1', slice });
});
afterEach(() => {
  vi.useRealTimers();
});

/** An own save of r1: the entered QTY, and CALC recalculated by the server in the same answer. */
function save(value: string, rowVersion: string): void {
  const request = {
    tableInstanceId: At.tableInstanceId, periodKey: At.periodKey, origin: 'UserEdit',
    rows: [{ rowKey: 'r1', baseVersion: null, cells: [{ columnCode: 'QTY', value, isEmpty: false }] }],
  } as unknown as PatchCellsRequest;
  const response = { rowVersions: { r1: rowVersion }, computedCells: [{ rowKey: 'r1', columnCode: 'CALC', value: '999' }] } as unknown as PatchCellsResponse;
  applyPatchLocally(client, request, response);
}

describe('server totals of a long table', () => {
  it('an own saved edit is added until a watermark covers it; a recalculated cell never is', async () => {
    apiFetch.mockResolvedValueOnce(answer(version(6)));
    const totals = engine();
    totals.ask(frame);
    await tick(0);
    expect(states).toEqual(['ready']);

    save('12', version(7));
    expect(totals.view(slice, None, None).get('QTY')).toEqual({ sum: '101.5', count: 9 });
    expect(totals.view(slice, None, None).get('CALC')).toEqual({ sum: '200', count: 9 });

    // The table was read again (a settled recalculation): the watermark has the edit, no delta on top.
    apiFetch.mockResolvedValueOnce(answer(version(8), '101.5'));
    totals.ask({});
    await tick(0);
    expect(totals.view(slice, None, None).get('QTY')).toEqual({ sum: '101.5', count: 9 });
  });

  it('F13: an unsaved edit of a late row does not enter the total that leaves the row out', async () => {
    apiFetch.mockResolvedValueOnce(answer(version(6)));
    const totals = engine();
    totals.ask(frame);
    await tick(0);
    const late = {
      ...slice,
      columns: slice.columns.map((c) => ({ ...c, leavesLateRowsOut: c.code === 'QTY' })),
      rows: slice.rows.map((r) => ({ ...r, addedAfterApproval: true })),
    } as TableSliceDto;
    const edits = new Map([['r1:QTY', { rowKey: 'r1', columnCode: 'QTY', value: '40' }]]);

    expect(totals.view(late, edits, None).get('QTY')).toEqual({ sum: '100', count: 9 });
  });

  it('an unsaved edit on the screen is in the sum; emptied - out of the count', async () => {
    apiFetch.mockResolvedValueOnce(answer(version(6)));
    const totals = engine();
    totals.ask(frame);
    await tick(0);

    const pending = (value: unknown) => new Map([['r1:QTY', { rowKey: 'r1', columnCode: 'QTY', value }]]);
    expect(totals.view(slice, pending('11'), None).get('QTY')).toEqual({ sum: '100.5', count: 9 });
    expect(totals.view(slice, pending(''), None).get('QTY')).toEqual({ sum: '89.5', count: 8 });
  });

  it('an edit of a cell left empty on purpose adds its whole number: such a cell never had the default of the column', async () => {
    apiFetch.mockResolvedValueOnce(answer(version(6)));
    const totals = engine();
    totals.ask(frame);
    await tick(0);
    const blank = {
      ...slice,
      columns: slice.columns.map((item) => (item.code === 'QTY' ? { ...item, defaultValue: '3' } : item)),
      rows: slice.rows.map((row) => ({ ...row, cells: { ...row.cells, QTY: null } })),
    } as unknown as TableSliceDto;
    const pending = new Map([['r1:QTY', { rowKey: 'r1', columnCode: 'QTY', value: '11' }]]);
    expect(totals.view(blank, pending, None).get('QTY')).toEqual({ sum: '111', count: 10 });
  });

  it('an unsaved edit stays in the sum when its row has left the cache; one of a balance row stays out of it', async () => {
    for (const [rowKind, sum] of [['Data', '100.5'], ['Balance', '100']] as const) {
      apiFetch.mockResolvedValueOnce(answer(version(6)));
      const totals = engine();
      totals.ask(frame);
      await tick(0);
      const loaded = { ...slice, rows: slice.rows.map((row) => ({ ...row, rowKind })) } as TableSliceDto;
      const pending = new Map([['r1:QTY', { rowKey: 'r1', columnCode: 'QTY', value: '11', before: '10.5' }]]);
      expect(totals.view(loaded, pending, None).get('QTY')?.sum).toBe(sum);
      expect(totals.view({ ...slice, rows: [] }, pending, None).get('QTY')?.sum).toBe(sum);
    }
  });

  it('the own edit of a balance or a group row, saved or not, is no part of the total: it holds a sum of other rows', async () => {
    for (const rowKind of ['Balance', 'Group', 'Header', 'Note']) {
      client = newClient();
      const structure = { ...slice, rows: slice.rows.map((row) => ({ ...row, rowKind })) } as TableSliceDto;
      storeOpened(client, At, frame, { from: 0, rowsetToken: 't1', slice: structure });
      apiFetch.mockResolvedValueOnce(answer(version(6)));
      const totals = engine();
      totals.ask(frame);
      await tick(0);
      save('12', version(7));
      const pending = new Map([['r1:QTY', { rowKey: 'r1', columnCode: 'QTY', value: '13' }]]);
      expect(totals.view(structure, None, None).get('QTY')).toEqual({ sum: '100', count: 9 });
      expect(totals.view(structure, pending, None).get('QTY')).toEqual({ sum: '100', count: 9 });
    }
  });

  it('a filtered view: the totals that came with the rows are shown without a request, own edits of rows outside it are no part of them', async () => {
    const inside = engine({ seed: answer(version(6)) });
    inside.ask(frame);
    save('12', version(7));
    expect(states).toEqual(['ready']);
    expect(inside.view(slice, None, None).get('QTY')?.sum).toBe('101.5');
    const pending = new Map([['r1:QTY', { rowKey: 'r1', columnCode: 'QTY', value: '13' }]]);
    const outside = engine({ seed: answer(version(6)), covers: () => false });
    outside.ask(frame);
    expect(outside.view(slice, pending, None).get('QTY')?.sum).toBe('100');
    expect(apiFetch).not.toHaveBeenCalled();
  });

  it('a filtered view not settled when it was applied is asked again; rows that are no longer the ones on the screen give no totals', async () => {
    const read = vi.fn().mockResolvedValueOnce(answer(version(6))).mockResolvedValueOnce(null);
    const totals = engine({ seed: answer(null, '777'), read });
    totals.ask(frame);
    expect(states).toEqual([]);
    await tick(TotalsRetryMs[0]);
    expect(states).toEqual(['ready']);
    totals.ask({});
    await tick(600_000);
    expect(states.at(-1)).toBe('unavailable');
    expect(read).toHaveBeenCalledTimes(2);
  });

  it('watermark null: the settled totals and own deltas stay, asked again after growing pauses, not in a loop', async () => {
    apiFetch.mockResolvedValueOnce(answer(version(6))).mockResolvedValue(answer(null, '777'));
    const totals = engine();
    totals.ask(frame);
    await tick(0);
    save('11.5', version(7));

    totals.ask({});
    await tick(0);
    expect(apiFetch).toHaveBeenCalledTimes(2);
    await tick(TotalsRetryMs[0] - 1);
    expect(apiFetch).toHaveBeenCalledTimes(2);
    await tick(1);
    expect(apiFetch).toHaveBeenCalledTimes(3);
    expect(totals.view(slice, None, None).get('QTY')?.sum).toBe('101');
    expect(states.at(-1)).toBe('ready');

    // Never settled: the retries end, and totals this old are not shown as current ones.
    await tick(600_000);
    expect(apiFetch).toHaveBeenCalledTimes(2 + TotalsRetryMs.length);
    expect(states.at(-1)).toBe('unavailable');
  });

  it('not settled and nothing settled before: still loading, an approximate sum is not shown', async () => {
    apiFetch.mockResolvedValueOnce(answer(null, '777')).mockResolvedValueOnce(answer(version(6)));
    const totals = engine();
    totals.ask(frame);
    await tick(0);
    expect(states).toEqual([]);
    expect(totals.view(slice, None, None).size).toBe(0);
    await tick(TotalsRetryMs[0]);
    expect(states).toEqual(['ready']);
  });

  it('503: unavailable at once, asked again, shown when it comes; 403: not asked again until the table is read', async () => {
    apiFetch.mockRejectedValueOnce(refusal(503)).mockResolvedValueOnce(answer(version(6)));
    const totals = engine();
    totals.ask(frame);
    await tick(0);
    expect(states).toEqual(['unavailable']);
    await tick(TotalsRetryMs[0]);
    expect(states).toEqual(['unavailable', 'ready']);

    apiFetch.mockRejectedValueOnce(refusal(403));
    totals.ask({});
    await tick(600_000);
    expect(apiFetch).toHaveBeenCalledTimes(3);
    expect(states.at(-1)).toBe('unavailable');
  });

  it('a hanging request: unavailable after the timeout and asked again; a new read of the table replaces it, its late answer is dropped', async () => {
    let late: (value: unknown) => void = () => undefined;
    apiFetch.mockReturnValueOnce(new Promise(() => undefined)).mockReturnValueOnce(new Promise((resolve) => (late = resolve)));
    const totals = engine();
    totals.ask(frame);
    await tick(TotalsTimeoutMs);
    expect(states).toEqual(['unavailable']);
    await tick(TotalsRetryMs[0]);
    expect(apiFetch).toHaveBeenCalledTimes(2);

    apiFetch.mockResolvedValueOnce(answer(version(9), '5'));
    totals.ask({});
    await tick(0);
    late(answer(version(6)));
    await tick(0);
    expect(totals.view(slice, None, None).get('QTY')?.sum).toBe('5');
  });
});
