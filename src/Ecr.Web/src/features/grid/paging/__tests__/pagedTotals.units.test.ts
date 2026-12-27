import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { PatchCellsRequest, PatchCellsResponse, TableSliceDto } from '@/api/types';
import { applyPatchLocally } from '../../cellPatchRequest';
import { storeOpened } from '../pageCache';
import type { SliceFrame } from '../pageFetch';
import { createPagedTotals, type PagedTotals } from '../pagedTotals';
import { At, client as newClient } from './paging.fixtures';

/**
 * E06: a long table whose rows have different units. The server sends a sum for each unit; an own edit goes to the sum of the unit of its
 * row, and another unit moves the number from one sum to the other. Invented data only.
 */
const version = (n: number): string => btoa(String.fromCharCode(0, 0, 0, 0, 0, 0, 0, n));
const slice = {
  tableInstanceId: At.tableInstanceId,
  periodKey: At.periodKey,
  columns: [
    { id: 1, code: 'QTY', dataType: 'Decimal', defaultValue: null, unitId: null, unitColumnCode: 'UOM' },
    { id: 2, code: 'UOM', dataType: 'Unit', defaultValue: null, unitId: null },
  ],
  rows: [{ rowKey: 'r1', rowVersion: version(5), rowKind: 'Data', cells: { QTY: '10', UOM: 7 }, defaults: null }],
  cellPermissions: {},
  cellConfirmations: {},
} as unknown as TableSliceDto;
const frame = { slice: { ...slice, rows: [] }, cellColumns: ['QTY', 'UOM'], totalRows: 900, pageRows: 1, rowsetToken: 't1' } as unknown as SliceFrame;
const seed = {
  columns: { QTY: { sum: '150', count: 9, units: [{ unitId: 7, sum: '100', count: 6 }, { unitId: 4, sum: '50', count: 3 }] } },
  watermark: version(6),
};
const None = new Map<string, never>();
const edits = (...cells: [string, unknown][]) =>
  new Map(cells.map(([columnCode, value]) => [`r1:${columnCode}`, { rowKey: 'r1', columnCode, value }]));

let client: ReturnType<typeof newClient>;
let totals: PagedTotals;
const units = (pending: Parameters<PagedTotals['view']>[1] = None, of = slice): unknown =>
  (totals.view(of, pending, None).get('QTY') as { units?: unknown } | undefined)?.units;

beforeEach(() => {
  client = newClient();
  storeOpened(client, At, frame, { from: 0, rowsetToken: 't1', slice });
  totals = createPagedTotals(client, At, { read: vi.fn(), seed }, vi.fn());
  totals.ask(frame);
});

function save(cells: readonly { columnCode: string; value: string }[]): void {
  applyPatchLocally(
    client,
    {
      tableInstanceId: At.tableInstanceId, periodKey: At.periodKey, origin: 'UserEdit',
      rows: [{ rowKey: 'r1', baseVersion: null, cells: cells.map((cell) => ({ ...cell, isEmpty: false })) }],
    } as unknown as PatchCellsRequest,
    { rowVersions: { r1: version(7) }, computedCells: [] } as unknown as PatchCellsResponse,
  );
}

describe('E06: server totals of a long table by unit', () => {
  it('the sums of the server are shown for each unit', () => {
    expect(units()).toEqual([{ unitId: 7, sum: '100', count: 6 }, { unitId: 4, sum: '50', count: 3 }]);
  });

  it('an unsaved number is added to the unit of its row', () => {
    expect(units(edits(['QTY', '12']))).toEqual([{ unitId: 7, sum: '102', count: 6 }, { unitId: 4, sum: '50', count: 3 }]);
  });

  it('an unsaved unit moves the number, once also when both are edited; a cleared unit moves it to the rows without one', () => {
    expect(units(edits(['UOM', 4]))).toEqual([{ unitId: 7, sum: '90', count: 5 }, { unitId: 4, sum: '60', count: 4 }]);
    expect(units(edits(['UOM', 4], ['QTY', '12']))).toEqual([{ unitId: 7, sum: '90', count: 5 }, { unitId: 4, sum: '62', count: 4 }]);
    expect(units(edits(['UOM', null]))).toEqual([
      { unitId: 7, sum: '90', count: 5 }, { unitId: 4, sum: '50', count: 3 }, { unitId: null, sum: '10', count: 1 },
    ]);
  });

  it('F13: neither the number nor the unit of a late row changes a total that leaves the row out', () => {
    const late = {
      ...slice,
      columns: slice.columns.map((column) => ({ ...column, leavesLateRowsOut: true })),
      rows: slice.rows.map((row) => ({ ...row, addedAfterApproval: true })),
    } as TableSliceDto;

    for (const pending of [edits(['QTY', '40']), edits(['UOM', 4]), edits(['UOM', 4], ['QTY', '40'])]) {
      expect(units(pending, late)).toEqual([{ unitId: 7, sum: '100', count: 6 }, { unitId: 4, sum: '50', count: 3 }]);
    }
  });

  it('a saved unit, alone or with the number, counts once', () => {
    save([{ columnCode: 'UOM', value: '4' }, { columnCode: 'QTY', value: '12' }]);
    expect(units()).toEqual([{ unitId: 7, sum: '90', count: 5 }, { unitId: 4, sum: '62', count: 4 }]);
  });

  it('a saved unit alone moves the number', () => {
    save([{ columnCode: 'UOM', value: '4' }]);
    expect(units()).toEqual([{ unitId: 7, sum: '90', count: 5 }, { unitId: 4, sum: '60', count: 4 }]);
  });
});
