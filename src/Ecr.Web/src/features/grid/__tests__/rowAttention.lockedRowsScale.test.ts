import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { lockedRowsOf } from '../rowAttention';

/**
 * Paging (DESIGN-doc-server-paging PR 2): the grid recomposes its slice on every page that lands, and `tableAttentionOf` →
 * `lockedRowsOf` runs on each. It scanned the whole table once PER ROW (`lockedColumnsOf(slice, rowKey)` filtered all rows),
 * i.e. rows² permission reads: a 5 000-row table blocked the main thread for 3-6 s per landed page (e2e `gridPagingLive`,
 * placeholders never filled within 10 s).
 *
 * ⛔ Counted, not timed: every `rowKey` read is counted, so the test is exact on any machine.
 */
const Rows = 5_000;

function bigSlice(): { slice: TableSliceDto; reads: () => number } {
  let reads = 0;
  const row = (i: number) => {
    const rowKey = `R${String(i + 1)}`;
    return Object.defineProperty(
      { label: `Row ${String(i + 1)}`, cells: { CODE: `C${String(i + 1)}`, QTY: i }, isOrphaned: false, ordinal: i + 1, rowKind: 'Dynamic', rowVersion: 'AA' },
      'rowKey',
      {
        enumerable: true,
        get: () => {
          reads += 1;
          return rowKey;
        },
      },
    );
  };
  const slice = {
    tableInstanceId: 7,
    periodKey: 202_609,
    columns: [
      { code: 'CODE', header: 'Code', dataType: 'String', lookupRegistryDefId: null },
      { code: 'QTY', header: 'Quantity', dataType: 'Decimal', lookupRegistryDefId: null },
    ],
    rows: Array.from({ length: Rows }, (_, i) => row(i)),
    cellPermissions: { 'R2500:QTY': 'PeriodClosed' },
    cellStyles: {},
    cellConfirmations: {},
  } as unknown as TableSliceDto;

  return { slice, reads: () => reads };
}

describe('lockedRowsOf on a large table', () => {
  it('finds the one locked row reading each row a bounded number of times (linear, not rows²)', () => {
    const { slice, reads } = bigSlice();

    const items = lockedRowsOf(slice);

    expect(items.map((item) => [item.rowKey, item.columnCode])).toEqual([['R2500', 'QTY']]);
    // rows × columns, a small constant factor allowed; the per-row whole-table scan read every row key once per row (rows²).
    expect(reads()).toBeLessThanOrEqual(4 * Rows * slice.columns.length);
  });
});
