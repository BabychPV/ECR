import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { columnTotals, totalOfColumn } from '../gridTotals';
import { useColumnTotals } from '../useColumnTotals';

/**
 * fx-total-ordinary-rows: a balance or a group row already holds a sum of other rows, so it never goes into Total.
 * The first sum of a long table is worked out in slices, and an unfinished sum is never shown.
 */
const column = (code: string, id: number): ColumnDto =>
  ({
    id, code, header: code, dataType: 'Decimal', ordinal: id, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
    displayFormat: null, defaultValue: null, lookupRegistryDefId: null, unitId: null, unitSymbol: null,
  }) as unknown as ColumnDto;
const row = (rowKey: string, rowKind: string, value: string | null): RowDto =>
  ({ rowKey, ordinal: 1, rowKind, label: null, rowVersion: 'v', cells: { A: value, B: value }, isOrphaned: false }) as unknown as RowDto;
const slice = (rows: RowDto[], columns = [column('A', 1), column('B', 2)]): TableSliceDto =>
  ({ tableInstanceId: 1, periodKey: 202609, columns, rows, cellPermissions: {}, cellConfirmations: {} }) as unknown as TableSliceDto;

const mixed = [row('g', 'Group', '30'), row('r1', 'Item', '10'), row('r2', 'Dynamic', '20'), row('b', 'Balance', '30'), row('n', 'Note', '7'), row('h', 'Header', '9')];

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe('Total counts ordinary rows only', () => {
  it('balance, group, header and note rows are left out of the sum and of the count', () => {
    expect(columnTotals(slice(mixed)).get('A')).toEqual({ sum: '30', count: 2 });
    expect(totalOfColumn(slice(mixed), column('A', 1), {})).toEqual({ sum: '30', count: 2 });
  });

  it('an unsaved edit counts in an ordinary row and not in a balance row', () => {
    const pending = new Map([
      ['r1:A', { rowKey: 'r1', columnCode: 'A', value: '11' }],
      ['b:A', { rowKey: 'b', columnCode: 'A', value: '1000' }],
    ]);
    expect(columnTotals(slice(mixed), { pending }).get('A')).toEqual({ sum: '31', count: 2 });
  });

  it('a new slice after an edit: the changed balance row does not move the total', () => {
    const before = slice(mixed);
    expect(columnTotals(before).get('A')?.sum).toBe('30');
    const after = { ...before, rows: mixed.map((r) => (r.rowKey === 'r1' ? row('r1', 'Item', '12') : r.rowKey === 'b' ? row('b', 'Balance', '32') : r)) };
    expect(columnTotals(after).get('A')).toEqual({ sum: '32', count: 2 });
  });

  it('only balance rows: no total, not a zero', () => {
    expect(columnTotals(slice([row('b', 'Balance', '5')])).size).toBe(0);
  });
});

describe('the first sum of a long table', () => {
  const long = (count: number): TableSliceDto => slice(Array.from({ length: count }, (_, i) => row(`r${String(i)}`, 'Item', String(i))));

  /** Every look at the clock costs a millisecond, so a slice ends after a known number of steps. */
  function slowClock(): void {
    vi.useFakeTimers();
    let now = 0;
    vi.spyOn(performance, 'now').mockImplementation(() => (now += 1));
  }

  it('comes in slices, never shows an unfinished sum and ends with the same numbers', async () => {
    slowClock();
    const base = long(20_000);
    const { result } = renderHook(() => useColumnTotals(base, {}));
    expect(result.current.size).toBe(0);
    await act(() => vi.runAllTimersAsync());
    expect(result.current.get('A')).toEqual({ sum: '199990000', count: 20_000 });
    expect([...result.current]).toEqual([...columnTotals(long(20_000))]);
  });

  it('a short table has its total at once', () => {
    slowClock();
    const { result } = renderHook(() => useColumnTotals(slice(mixed), {}));
    expect(result.current.get('A')?.sum).toBe('30');
  });

  it('keeps the previous total while the re-read table is summed, and stops when the table is closed', async () => {
    slowClock();
    const first = long(20_000);
    const { result, rerender, unmount } = renderHook(({ s }) => useColumnTotals(s, {}), { initialProps: { s: first } });
    await act(() => vi.runAllTimersAsync());
    const shown = result.current.get('A');
    rerender({ s: { ...first, rows: first.rows.map((r) => row(r.rowKey, 'Item', '1')) } });
    expect(result.current.get('A')).toEqual(shown);
    await act(() => vi.runAllTimersAsync());
    expect(result.current.get('A')?.sum).toBe('20000');

    rerender({ s: long(20_000) });
    expect(vi.getTimerCount()).toBeGreaterThan(0);
    unmount();
    expect(vi.getTimerCount()).toBe(0);
  });
});
