import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { applyQuery, type TableQuery } from '../tableQuery';

/**
 * AC-P: synthetic table of 6 500 rows x 62 columns with mixed data types (String/Decimal/Int/Lookup/Formula/Calculated).
 * ALL rows, no sampling or truncation; grid virtualisation does not apply here (a full pass over every row is measured).
 * Numbers go to stdout (`[perf]`): median, p95 and worst.
 */
const Types = ['String', 'Decimal', 'Decimal', 'Int', 'Lookup', 'Formula', 'Calculated', 'Decimal'];

function build(rowsCount: number, colsCount: number): TableSliceDto {
  let s = 42;
  const r = (): number => ((s = (s * 1664525 + 1013904223) % 4294967296) / 4294967296);
  const columns = Array.from({ length: colsCount }, (_, i) => ({
    code: `C${i}`, dataType: Types[i % Types.length], defaultValue: null, displayFormat: null, header: `Column ${i}`, id: i, isReadOnly: false,
    isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: i % Types.length === 4 ? 1 : null, ordinal: i, unitId: null, unitSymbol: null,
    scale: i % Types.length === 1 ? 3 : null,
  })) as unknown as ColumnDto[];
  const rows = Array.from({ length: rowsCount }, (_, n) => {
    const cells: Record<string, unknown> = {};
    for (const c of columns) {
      if (r() < 0.2) continue;
      switch (c.dataType) {
        case 'String': cells[c.code] = `item ${Math.floor(r() * 500)} text`; break;
        case 'Lookup': cells[c.code] = String(1 + Math.floor(r() * 40)); break;
        case 'Int': cells[c.code] = String(Math.floor(r() * 1000)); break;
        default: cells[c.code] = (r() * 10000).toFixed(6);
      }
    }
    return { rowKey: `row-${n}`, rowKind: 'Item', ordinal: n, label: `Row ${n}`, isOrphaned: false, rowVersion: 'v', cells } as unknown as RowDto;
  });
  return { columns, rows, periodKey: 202601, tableInstanceId: 1 } as unknown as TableSliceDto;
}

const stats = (ms: number[]): { median: number; p95: number; worst: number } => {
  const sorted = [...ms].sort((a, b) => a - b);
  return {
    median: sorted[Math.floor(sorted.length / 2)]!,
    p95: sorted[Math.min(sorted.length - 1, Math.ceil(sorted.length * 0.95) - 1)]!,
    worst: sorted[sorted.length - 1]!,
  };
};

describe('tableQuery perf: 6 500 × 62', () => {
  const data = build(6500, 62);
  afterEach(() => vi.restoreAllMocks());
  const q: TableQuery = {
    filters: [{ col: 'C1', op: 'ge', v: '2500' }, { col: 'C0', op: 'contains', v: 'item 1' }, { col: 'C4', op: 'in', vs: ['1', '2', '3', '4', '5', '6', '7', '8', '9', '10'] }],
    sort: [{ col: 'C7', dir: 'desc' }, { col: 'C0', dir: 'asc' }],
  };

  it('фільтр + сортування за всіма рядками: медіана й найгірше в межах бюджету', () => {
    applyQuery(data, q); // прогрів JIT — як у живій сесії після першого застосування
    // AC-P: 0 HTTP requests per action - the engine works on the slice already in memory.
    const fetchSpy = vi.fn(() => Promise.reject(new Error('no network in tableQuery')));
    vi.stubGlobal('fetch', fetchSpy);
    const xhrOpen = vi.spyOn(XMLHttpRequest.prototype, 'open');
    const times: number[] = [];
    let matched = 0;
    for (let i = 0; i < 40; i++) {
      const t0 = performance.now();
      matched = applyQuery(data, q).matched;
      times.push(performance.now() - t0);
    }
    const { median, p95, worst } = stats(times);
    process.stdout.write(
      `[perf] 6500x62 filter(3)+sort(2): median ${median.toFixed(1)} ms, p95 ${p95.toFixed(1)} ms, worst ${worst.toFixed(1)} ms, ` +
        `matched ${matched}/6500, http ${fetchSpy.mock.calls.length + xhrOpen.mock.calls.length}` + '\n',
    );
    expect(fetchSpy).not.toHaveBeenCalled();
    expect(xhrOpen).not.toHaveBeenCalled();
    expect(matched).toBeGreaterThan(0);
    expect(matched).toBeLessThan(6500);
    expect(median).toBeLessThan(50);
    expect(p95).toBeLessThanOrEqual(150);
  });

  it('лише сортування й лише фільтр', () => {
    for (const [name, query] of [['filter', { filters: q.filters, sort: [] }], ['sort', { filters: [], sort: q.sort }]] as const) {
      const times: number[] = [];
      for (let i = 0; i < 15; i++) {
        const t0 = performance.now();
        applyQuery(data, query);
        times.push(performance.now() - t0);
      }
      const { median, p95 } = stats(times);
      process.stdout.write(`[perf] 6500x62 ${name}: median ${median.toFixed(1)} ms, p95 ${p95.toFixed(1)} ms` + '\n');
      expect(p95).toBeLessThanOrEqual(150);
    }
  });

  it('nested groups (depth 3 via parentRowKey): filter + sort p95 within the same budget', () => {
    // Same 6 500 rows: every 130th a root group, every 26th a nested group, every 13th a group at depth 3, the rest items.
    let root = '';
    let mid = '';
    let leaf = '';
    const rows = data.rows.map((row, n) => {
      if (n % 130 === 0) return { ...row, rowKind: 'Group', parentRowKey: null, rowKey: (root = mid = leaf = row.rowKey) };
      if (n % 26 === 0) return { ...row, rowKind: 'Group', parentRowKey: root, rowKey: (mid = leaf = row.rowKey) };
      if (n % 13 === 0) return { ...row, rowKind: 'Group', parentRowKey: mid, rowKey: (leaf = row.rowKey) };
      return { ...row, parentRowKey: leaf };
    }) as unknown as RowDto[];
    const tree = { ...data, rows };
    applyQuery(tree, q);
    const times: number[] = [];
    let groups = 0;
    for (let i = 0; i < 40; i++) {
      const t0 = performance.now();
      groups = applyQuery(tree, q).groups.size;
      times.push(performance.now() - t0);
    }
    const { median, p95, worst } = stats(times);
    process.stdout.write(
      `[perf] 6500x62 nested depth 3 filter(3)+sort(2): median ${median.toFixed(1)} ms, p95 ${p95.toFixed(1)} ms, worst ${worst.toFixed(1)} ms, groups ${groups}` + '\n',
    );
    expect(groups).toBe(500);
    expect(p95).toBeLessThanOrEqual(150);
  });

  it('пам\'ять не росте при багатьох повторних застосуваннях', () => {
    applyQuery(data, q);
    globalThis.gc?.();
    const before = process.memoryUsage().heapUsed;
    for (let i = 0; i < 100; i++) applyQuery(data, q);
    globalThis.gc?.();
    const growthMb = (process.memoryUsage().heapUsed - before) / 1024 / 1024;
    process.stdout.write(`[perf] heap growth after 100 re-applies: ${growthMb.toFixed(1)} MB (gc ${globalThis.gc === undefined ? 'off' : 'on'})` + '\n');
    expect(growthMb).toBeLessThan(60);
  });
});
