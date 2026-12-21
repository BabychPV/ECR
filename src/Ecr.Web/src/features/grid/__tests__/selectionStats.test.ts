import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { selectionStats } from '../selectionStats';

/** UI-23: Count / Sum / Average of the selected range (grid status line). */

const slice = {
  tableInstanceId: 1,
  periodKey: 202610,
  columns: [
    { code: 'A', header: 'A', dataType: 'Decimal' },
    { code: 'B', header: 'B', dataType: 'Decimal' },
  ],
  rows: [{ rowKey: 'R1' }, { rowKey: 'R2' }, { rowKey: 'R3' }],
} as unknown as TableSliceDto;

// Column 0 is the row label, as in a grid with labels.
const columns = [{ prop: '__label' }, { prop: 'A' }, { prop: 'B' }];

const rows = [
  { __label: 'Row 1', A: '0.1', B: '10' },
  { __label: 'Row 2', A: '0.2', B: '' },
  { __label: 'Row 3', A: '12345678901234567.0000000000000001', B: 'н/д' },
];

describe('selectionStats', () => {
  it('одна комірка — підсумку немає (рядок показує розмір таблиці)', () => {
    expect(selectionStats({ slice, columns, rows, range: { fromRow: 0, toRow: 0, fromColumn: 1, toColumn: 1 } })).toBeNull();
  });

  it('сума десяткова без похибки Number; порожні й нечислові не беруть участі; підпис пропущено', () => {
    const stats = selectionStats({ slice, columns, rows, range: { fromRow: 0, toRow: 1, fromColumn: 0, toColumn: 2 } });

    // 0.1 + 0.2 + 10 — exactly 10.3, not 10.300000000000001.
    expect(stats).toEqual({ count: 3, sum: '10.3', average: '3.43333' });
  });

  it('великі decimal(25,16) — точно', () => {
    const stats = selectionStats({ slice, columns, rows, range: { fromRow: 1, toRow: 2, fromColumn: 1, toColumn: 1 } });

    expect(stats?.sum).toBe('12345678901234567.2000000000000001');
    expect(stats?.count).toBe(2);
  });

  it('незбережена правка перекриває модель', () => {
    const pending = new Map([['R2:B', { rowKey: 'R2', columnCode: 'B', value: '5' }]]);
    const stats = selectionStats({ slice, columns, rows, range: { fromRow: 0, toRow: 1, fromColumn: 2, toColumn: 2 }, pending });

    expect(stats).toEqual({ count: 2, sum: '15', average: '7.5' });
  });

  it('середнє округлюється половиною від нуля', () => {
    const negative = [{ A: '-1' }, { A: '-1' }, { A: '-0.0001' }];
    const stats = selectionStats({
      slice,
      columns: [{ prop: 'A' }],
      rows: negative,
      range: { fromRow: 0, toRow: 2, fromColumn: 0, toColumn: 0 },
    });

    // −2.0001 / 3 = −0.66670000… → −0.66670000 at scale 4 + 4.
    expect(stats?.sum).toBe('-2.0001');
    expect(stats?.average).toBe('-0.6667');
  });

  it('N3-03: Lookup/Unit/текст не додаються (Id довідника — не вимірювання)', () => {
    const mixed = {
      ...slice,
      columns: [
        { code: 'L', header: 'L', dataType: 'Lookup' },
        { code: 'D', header: 'D', dataType: 'Decimal' },
        { code: 'U', header: 'U', dataType: 'Unit' },
        { code: 'T', header: 'T', dataType: 'Text' },
      ],
    } as unknown as TableSliceDto;
    const mixedRows = [
      { L: '17', D: '1', U: '5', T: '100' },
      { L: '23', D: '2', U: '6', T: '200' },
    ];

    const stats = selectionStats({
      slice: mixed,
      columns: [{ prop: 'L' }, { prop: 'D' }, { prop: 'U' }, { prop: 'T' }],
      rows: mixedRows,
      range: { fromRow: 0, toRow: 1, fromColumn: 0, toColumn: 3 },
    });

    expect(stats?.sum).toBe('3');
    expect(stats?.count).toBe(2);
  });
  it('Ctrl+A по великій таблиці (1 000 000 чисел) — без RangeError від розгортання аргументів', () => {
    const count = 1_000_000;
    const big = Array.from({ length: count }, (_, index) => ({ A: index === 0 ? '0.5' : '1' }));
    const bigSlice = { ...slice, rows: big.map((_, index) => ({ rowKey: `R${String(index)}` })) } as unknown as TableSliceDto;
    const stats = selectionStats({
      slice: bigSlice,
      columns: [{ prop: 'A' }],
      rows: big,
      range: { fromRow: 0, toRow: count - 1, fromColumn: 0, toColumn: 0 },
    });

    expect(stats?.count).toBe(count);
    expect(stats?.sum).toBe('999999.5');
  });
});
