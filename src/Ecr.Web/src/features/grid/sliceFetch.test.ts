import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { decide } from './permissions';
import { compactSlice, expandCompactSlice } from './sliceFetch';

/**
 * perf-doc93: the compact slice is expanded into THE SAME `TableSliceDto`: an explicit empty (`null`) stays, an absent
 * cell stays absent, the typical row fields are restored. Mutation: skip a `null` pair, mix up the column
 * index or fail to restore `ordinal`/`isOrphaned` → red.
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

  it('round-trips parentRowKey under the short name p; absent p adds no field', () => {
    const nested = { ...slice, rows: [slice.rows[0]!, { ...slice.rows[1]!, parentRowKey: 'r1' }] } as unknown as TableSliceDto;
    const compact = compactSlice(nested);
    expect((compact.rows[1] as { p?: string }).p).toBe('r1');
    expect('p' in compact.rows[0]!).toBe(false);

    const back = expandCompactSlice(compact);
    expect(back).toEqual(nested);
    expect('parentRowKey' in back.rows[0]!).toBe(false);
  });

  it('F13: round-trips the mark of a row added after the approval under the short name a', () => {
    const marked = { ...slice, rows: [slice.rows[0]!, { ...slice.rows[1]!, addedAfterApproval: true }] } as unknown as TableSliceDto;
    const compact = compactSlice(marked);
    expect((compact.rows[1] as { a?: boolean }).a).toBe(true);
    expect('a' in compact.rows[0]!).toBe(false);
    expect(expandCompactSlice(compact)).toEqual(marked);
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

  /**
   * ✎ D3 (all1217): cell permissions and formats come in groups (column × value → row indices) — expanded, these are
   * THE SAME maps; a cell with a refusal stays NOT editable (`decide`), empty permissions — an input cell is editable.
   * Mutations: do not expand groups / silently skip a group out of range → red.
   */
  describe('grouped cell maps (D3)', () => {
    const decimal = { code: 'W', dataType: 'Decimal', isReadOnly: false } as unknown as Parameters<typeof decide>[2];
    const grouped = (permissions: unknown, formats?: unknown) =>
      ({
        slice: { ...slice, rows: [], cellPermissions: { 'gone:W': 'PeriodClosed' }, cellFormats: {} },
        cellColumns: ['A', 'W'],
        rows: [
          { k: 'r:1', v: 'v1', c: [0, '1'], t: 'Data' },
          { k: 'r2', v: 'v2', c: [], t: 'Data' },
          { k: 'r3', v: 'v3', c: [], t: 'Data' },
        ],
        permissions,
        formats,
      }) as unknown as Parameters<typeof expandCompactSlice>[0];

    it('expands groups into the same per-cell maps; a calculated cell stays read-only', () => {
      const green = { backgroundHex: 'format-1', foregroundHex: null, isBold: false, pattern: null };
      const back = expandCompactSlice(
        grouped(
          { values: ['CalculatedCell', 'ColumnReadOnly'], groups: [{ c: 1, v: 0, r: [0, 2] }, { c: 0, v: 1, r: [1] }] },
          { values: [green], groups: [{ c: 0, v: 0, r: [0, 1, 2] }] },
        ),
      );
      expect(back.cellPermissions).toEqual({ 'gone:W': 'PeriodClosed', 'r:1:W': 'CalculatedCell', 'r3:W': 'CalculatedCell', 'r2:A': 'ColumnReadOnly' });
      expect(back.cellFormats).toEqual({ 'r:1:A': green, 'r2:A': green, 'r3:A': green });
      expect(decide(back, 'r3', decimal)).toMatchObject({ editable: false, reason: 'CalculatedCell' });
      expect(decide(back, 'r:1', decimal)).toMatchObject({ editable: false, reason: 'CalculatedCell' });
      expect(decide(back, 'r2', decimal).editable).toBe(true);
    });

    it('empty permissions: no groups, input cell editable', () => {
      const back = expandCompactSlice({ ...grouped(undefined), slice: { ...slice, rows: [], cellPermissions: {} } });
      expect(back.cellPermissions).toEqual({});
      expect(decide(back, 'r2', decimal).editable).toBe(true);
    });

    it('a group out of range fails the read instead of dropping a denial', () => {
      expect(() => expandCompactSlice(grouped({ values: ['CalculatedCell'], groups: [{ c: 1, v: 0, r: [7] }] }))).toThrow(/out of range/);
      expect(() => expandCompactSlice(grouped({ values: ['CalculatedCell'], groups: [{ c: 9, v: 0, r: [0] }] }))).toThrow(/out of range/);
    });
  });
});