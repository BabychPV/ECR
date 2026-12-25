import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { applyQuery, type TableQuery } from '../tableQuery';

/**
 * AC-P: synthetic table of 6 500 rows x 62 columns with mixed data types (String/Decimal/Int/Lookup/Formula/Calculated).
 * ALL rows, no sampling or truncation; grid virtualisation does not apply here (a full pass over every row is measured).
 *
 * ⛔ Judged by the growth between a quarter of the table and the whole of it, not by milliseconds: p95 of 69 ms alone was 189 ms on a
 * busy PC against a budget of 150. Four times the rows take about four to five times as long (n log n of the sort); a step that goes
 * through all rows for each of them takes sixteen. The times go to stdout (`[perf]`).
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

const Small = 1625;
const Large = 4 * Small;
const Rounds = 9;
const GrowthLimit = 10;

/** The sizes take turns, so that a busy moment of the machine hits both; the best of the rounds counts. */
function expectAboutLinear(name: string, small: TableSliceDto, large: TableSliceDto, query: TableQuery): void {
  const time = (data: TableSliceDto): number => {
    const t0 = performance.now();
    applyQuery(data, query);
    return performance.now() - t0;
  };
  time(small); // JIT warm-up, as in a live session after the first apply
  time(large);
  let ofSmall = Infinity;
  let ofLarge = Infinity;
  for (let i = 0; i < Rounds; i++) {
    ofSmall = Math.min(ofSmall, time(small));
    ofLarge = Math.min(ofLarge, time(large));
  }
  const growth = ofLarge / ofSmall;
  process.stdout.write(`[perf] ${name}: ${Small} rows ${ofSmall.toFixed(1)} ms, ${Large} rows ${ofLarge.toFixed(1)} ms, growth ${growth.toFixed(1)}` + '\n');
  expect(growth, `${name}: four times the rows`).toBeLessThan(GrowthLimit);
}

/** Every 130th row a root group, every 26th a nested group, every 13th a group at depth 3, the rest items. */
function treeOf(data: TableSliceDto): TableSliceDto {
  let root = '';
  let mid = '';
  let leaf = '';
  const rows = data.rows.map((row, n) => {
    if (n % 130 === 0) return { ...row, rowKind: 'Group', parentRowKey: null, rowKey: (root = mid = leaf = row.rowKey) };
    if (n % 26 === 0) return { ...row, rowKind: 'Group', parentRowKey: root, rowKey: (mid = leaf = row.rowKey) };
    if (n % 13 === 0) return { ...row, rowKind: 'Group', parentRowKey: mid, rowKey: (leaf = row.rowKey) };
    return { ...row, parentRowKey: leaf };
  }) as unknown as RowDto[];
  return { ...data, rows };
}

describe('tableQuery perf: 6 500 × 62', () => {
  const data = build(Large, 62);
  const quarter = build(Small, 62);
  afterEach(() => vi.restoreAllMocks());
  const q: TableQuery = {
    filters: [{ col: 'C1', op: 'ge', v: '2500' }, { col: 'C0', op: 'contains', v: 'item 1' }, { col: 'C4', op: 'in', vs: ['1', '2', '3', '4', '5', '6', '7', '8', '9', '10'] }],
    sort: [{ col: 'C7', dir: 'desc' }, { col: 'C0', dir: 'asc' }],
  };

  it('фільтр + сортування за всіма рядками: час росте разом із кількістю рядків, без запитів', () => {
    // AC-P: 0 HTTP requests per action - the engine works on the slice already in memory.
    const fetchSpy = vi.fn(() => Promise.reject(new Error('no network in tableQuery')));
    vi.stubGlobal('fetch', fetchSpy);
    const xhrOpen = vi.spyOn(XMLHttpRequest.prototype, 'open');
    const matched = applyQuery(data, q).matched;
    expectAboutLinear('filter(3)+sort(2)', quarter, data, q);
    expect(fetchSpy).not.toHaveBeenCalled();
    expect(xhrOpen).not.toHaveBeenCalled();
    expect(matched).toBeGreaterThan(0);
    expect(matched).toBeLessThan(Large);
  });

  it('лише сортування й лише фільтр', () => {
    expectAboutLinear('filter', quarter, data, { filters: q.filters, sort: [] });
    expectAboutLinear('sort', quarter, data, { filters: [], sort: q.sort });
  });

  it('nested groups (depth 3 via parentRowKey): filter + sort grows as the flat one', () => {
    const tree = treeOf(data);
    expect(applyQuery(tree, q).groups.size).toBe(500);
    expectAboutLinear('nested depth 3 filter(3)+sort(2)', treeOf(quarter), tree, q);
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
