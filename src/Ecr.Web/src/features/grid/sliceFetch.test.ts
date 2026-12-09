import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { compactSlice, expandCompactSlice } from './sliceFetch';

/**
 * perf-doc93: компактний зріз розгортається в ТОЙ САМИЙ `TableSliceDto`: явна порожнеча (`null`) лишається, відсутня
 * комірка лишається відсутньою, типові поля рядка відновлюються. Мутація: пропустити `null`-пару, переплутати індекс
 * колонки чи не відновити `ordinal`/`isOrphaned` → червоне.
 */
describe('sliceFetch', () => {
  const slice = {
    tableInstanceId: 55,
    periodKey: 202601,
    columns: [],
    cellPermissions: {},
    cellConfirmations: {},
    rows: [
      { rowKey: 'r1', ordinal: 0, rowKind: 'Data', label: null, rowVersion: 'v1', cells: { A: '6', B: null }, isOrphaned: false, style: null, defaults: null },
      { rowKey: 'r2', ordinal: 3, rowKind: 'Total', label: 'Разом', rowVersion: 'v2', cells: { C: 'x', A: '0.05' }, isOrphaned: true, style: null, defaults: { A: '1' } },
    ],
  } as unknown as TableSliceDto;

  it('round-trips every cell, explicit null and row defaults', () => {
    const compact = compactSlice(slice);
    expect(compact.cellColumns).toEqual(['A', 'B', 'C']);
    expect(compact.rows[0]).toEqual({ k: 'r1', v: 'v1', c: [0, '6', 1, null], t: 'Data' });

    const back = expandCompactSlice(compact);
    expect(back).toEqual(slice);
    expect('B' in (back.rows[0]?.cells ?? {})).toBe(true);
    expect('B' in (back.rows[1]?.cells ?? {})).toBe(false);
  });

  it('expands a server body with absent optional fields to defaults', () => {
    const back = expandCompactSlice({
      slice: { ...slice, rows: [] },
      cellColumns: ['Z'],
      rows: [{ k: 'r9', v: 'v9', c: [0, '1'], t: 'Data' }],
    } as unknown as Parameters<typeof expandCompactSlice>[0]);
    expect(back.rows).toEqual([
      { rowKey: 'r9', ordinal: 0, rowKind: 'Data', label: null, rowVersion: 'v9', cells: { Z: '1' }, isOrphaned: false, style: null, defaults: null },
    ]);
  });
});
