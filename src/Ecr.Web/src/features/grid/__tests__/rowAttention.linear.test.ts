import { describe, expect, it } from 'vitest';
import type { RowDto, TableSliceDto } from '@/api/types';
import { lockedRowsOf, tableAttentionOf } from '../rowAttention';

/**
 * fx-table-filter-freeze-counts: a second of a frozen page on a 6,430-row table was a search over ALL rows for EVERY row. The guard counts
 * how many times a row is read, not milliseconds: the number per row must not grow with the table.
 */
const Codes = Array.from({ length: 12 }, (_, i) => `C${String(i)}`);

function table(count: number, closedEvery: number, orphanEvery: number): { slice: TableSliceDto; reads: () => number } {
  let reads = 0;
  const permissions: Record<string, string> = {};
  const rows = Array.from({ length: count }, (_, i): RowDto => {
    const rowKey = `r${String(i)}`;
    if (i % closedEvery === 0) permissions[`${rowKey}:C1`] = 'PeriodClosed';
    const row = { rowKind: 'Dynamic', label: null, ordinal: i, isOrphaned: i % orphanEvery === 0, rowVersion: 'v', cells: {} };

    return Object.defineProperty(row, 'rowKey', { enumerable: true, get: () => ((reads += 1), rowKey) }) as unknown as RowDto;
  });
  const columns = Codes.map((code, i) => ({ code, header: code, id: i, ordinal: i, dataType: 'Decimal', defaultValue: null, lookupRegistryDefId: null }));

  return { slice: { periodKey: 202601, tableInstanceId: 1, cellPermissions: permissions, cellConfirmations: {}, columns, rows } as unknown as TableSliceDto, reads: () => reads };
}

describe('row states of a table: every row is visited a constant number of times', () => {
  it.each([
    ['closed months, no row closed', 1e9, 1e9],
    ['closed months, every row closed', 1, 1e9],
    ['lost references in every row', 1e9, 1],
    ['both in every row', 1, 1],
  ])('%s', (_name, closedEvery, orphanEvery) => {
    const perRow = (count: number): number => {
      const { slice, reads } = table(count, closedEvery, orphanEvery);
      tableAttentionOf(slice);

      return reads() / count;
    };
    const small = perRow(100);
    const large = perRow(2000);

    expect(large, `reads of a row: ${small.toFixed(1)} at 100 rows, ${large.toFixed(1)} at 2,000`).toBeLessThanOrEqual(small + 1);
    expect(large).toBeLessThanOrEqual(4 * Codes.length + 20);
  });

  it('the closed rows are the same as by a plain look at the permissions', () => {
    const { slice } = table(300, 7, 1e9);
    expect(lockedRowsOf(slice).map((item) => item.rowKey)).toEqual(slice.rows.filter((_, i) => i % 7 === 0).map((row) => row.rowKey));
  });
});
