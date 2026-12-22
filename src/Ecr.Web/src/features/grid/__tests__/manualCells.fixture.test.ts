import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { manualIndexOf } from '../formulaOverride';

/**
 * One rule for both ends: which cells are manual and in what order they are walked. The fixture is run here against `manualIndexOf`
 * (a table of one page) and by `ManualCellIndexFixtureTests` against the server's index (a longer table).
 */
interface Case {
  readonly id: string;
  readonly rows: readonly string[];
  readonly columns: readonly string[];
  readonly marks: readonly string[];
  readonly expect: readonly string[];
}

const fixture = JSON.parse(readFileSync(path.resolve(__dirname, '../../../../../../tests/fixtures/manual-cells.json'), 'utf8')) as {
  readonly cases: readonly Case[];
};

describe('manual cells: the shared fixture', () => {
  it.each(fixture.cases.map((item) => [item.id, item] as const))('%s', (_, item) => {
    const slice = {
      rows: item.rows.map((rowKey) => ({ rowKey })),
      columns: item.columns.map((code) => ({ code })),
      formulaOverride: { manualCells: Object.fromEntries(item.marks.map((key) => [key, {}])) },
    } as unknown as TableSliceDto;
    const index = manualIndexOf(slice);

    expect(index.cells.map((cell) => `${cell.rowKey}:${cell.columnCode}`)).toEqual(item.expect);
    expect([...index.rowKeys]).toEqual([...new Set(item.expect.map((key) => key.split(':')[0]))]);
  });
});
