import { describe, expect, it } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { applyQuery, type TableQuery } from '../tableQuery';

/**
 * AC-P (100 одночасних користувачів): форма найбільшої живої таблиці — doc 93, 6 430 рядків × 62 колонки з реальними
 * типами (String/Decimal/Int/Lookup/Formula/Calculated). ВСІ рядки, без вибірки й усічення; віртуалізація тут не
 * застосовується (вимірюється повний прохід по всіх рядках). Цифри — в stdout (`[perf]`), медіана й найгірше.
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

const stats = (ms: number[]): { median: number; worst: number } => {
  const sorted = [...ms].sort((a, b) => a - b);
  return { median: sorted[Math.floor(sorted.length / 2)]!, worst: sorted[sorted.length - 1]! };
};

describe('tableQuery perf: 6 430 × 62', () => {
  const data = build(6430, 62);
  const q: TableQuery = {
    filters: [{ col: 'C1', op: 'ge', v: '2500' }, { col: 'C0', op: 'contains', v: 'item 1' }, { col: 'C4', op: 'in', vs: ['1', '2', '3', '4', '5', '6', '7', '8', '9', '10'] }],
    sort: [{ col: 'C7', dir: 'desc' }, { col: 'C0', dir: 'asc' }],
  };

  it('фільтр + сортування за всіма рядками: медіана й найгірше в межах бюджету', () => {
    applyQuery(data, q); // прогрів JIT — як у живій сесії після першого застосування
    const times: number[] = [];
    let matched = 0;
    for (let i = 0; i < 25; i++) {
      const t0 = performance.now();
      matched = applyQuery(data, q).matched;
      times.push(performance.now() - t0);
    }
    const { median, worst } = stats(times);
    process.stdout.write(`[perf] 6430x62 filter(3)+sort(2): median ${median.toFixed(1)} ms, worst ${worst.toFixed(1)} ms, matched ${matched}/6430` + '\n');
    expect(matched).toBeGreaterThan(0);
    expect(matched).toBeLessThan(6430);
    expect(median).toBeLessThan(50);
    expect(worst).toBeLessThan(150);
  });

  it('лише сортування й лише фільтр', () => {
    for (const [name, query] of [['filter', { filters: q.filters, sort: [] }], ['sort', { filters: [], sort: q.sort }]] as const) {
      const times: number[] = [];
      for (let i = 0; i < 15; i++) {
        const t0 = performance.now();
        applyQuery(data, query);
        times.push(performance.now() - t0);
      }
      const { median, worst } = stats(times);
      process.stdout.write(`[perf] 6430x62 ${name}: median ${median.toFixed(1)} ms, worst ${worst.toFixed(1)} ms` + '\n');
      expect(worst).toBeLessThan(150);
    }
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
