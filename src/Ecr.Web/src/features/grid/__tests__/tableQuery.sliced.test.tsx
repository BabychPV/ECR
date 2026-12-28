import type { JSX } from 'react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, renderHook } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { RowDto, TableSliceDto } from '@/api/types';
import { TableQueryBar } from '../TableQueryBar';
import { filterEditorPiece } from '../gridPieces';
import { useTableQueryView } from '../useTableQueryView';
import * as engine from '../tableQuery';
import type { TableQuery } from '../tableQuery';
import { createGridRowsCache } from '../gridRowModels';
import { columnTotals } from '../gridTotals';

/** fx-table-filter-freeze-counts: a long table is worked through in slices; a newer query or «Cancel» stops the older work. */
const column = (code: string, dataType: string, id: number): Record<string, unknown> => ({
  code, dataType, defaultValue: null, displayFormat: null, header: code, id, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
  lookupRegistryDefId: null, ordinal: id, unitId: null, unitSymbol: null, scale: null,
});
const table = (count: number): TableSliceDto =>
  ({
    columns: [column('A', 'Decimal', 1), column('N', 'String', 2)], periodKey: 1, tableInstanceId: 1, cellPermissions: {}, cellConfirmations: {},
    rows: Array.from({ length: count }, (_, i) => ({
      rowKey: `r${String(i)}`, rowKind: 'Item', cells: { A: String((i * 7919) % 1000), N: `n${String(i % 13)}` }, ordinal: i, isOrphaned: false, label: null, rowVersion: 'v',
    })) as unknown as RowDto[],
  }) as unknown as TableSliceDto;
const atLeast = (v: string, sort: TableQuery['sort'] = []): TableQuery => ({ filters: [{ col: 'A', op: 'ge', v }], sort });

afterEach(() => vi.useRealTimers());

// The grid preloads the editor of «+ Filter» when it mounts; here there is only the bar.
beforeAll(async () => {
  await filterEditorPiece.get();
});

describe('useTableQueryView on a long table', () => {
  it('keeps the previous view while busy, then gives the same rows as the plain engine', async () => {
    vi.useFakeTimers();
    const base = table(5000);
    const ctx = { current: {} };
    const { result, rerender } = renderHook(({ q }) => useTableQueryView(base, q, ctx, engine), { initialProps: { q: atLeast('500') } });
    expect(result.current.busy).toBe(true);
    expect(result.current.view).toBe(base);
    await act(() => vi.runAllTimersAsync());
    expect(result.current.busy).toBe(false);
    expect(result.current.view?.rows.map((row) => row.rowKey)).toEqual(engine.applyQuery(base, atLeast('500')).order);

    const first = result.current.view;
    rerender({ q: atLeast('900') });
    expect(result.current.busy).toBe(true);
    expect(result.current.view).toBe(first); // the same object: the grid rebuilds nothing while waiting
    expect(result.current.applied).toEqual(atLeast('500'));
    rerender({ q: atLeast('500') }); // «Cancel»: back to the query on the screen - no new work
    expect(result.current.busy).toBe(false);
    expect(result.current.view).toBe(first);
    await act(() => vi.runAllTimersAsync());
    expect(result.current.result?.matched).toBe(engine.applyQuery(base, atLeast('500')).matched);
  });

  it('a newer query wins over the older one that has not finished', async () => {
    vi.useFakeTimers();
    const base = table(5000);
    const ctx = { current: {} };
    const { result, rerender } = renderHook(({ q }) => useTableQueryView(base, q, ctx, engine), { initialProps: { q: atLeast('100') } });
    rerender({ q: atLeast('990') });
    await act(() => vi.runAllTimersAsync());
    expect(result.current.result?.matched).toBe(engine.applyQuery(base, atLeast('990')).matched);
    expect(result.current.applied).toEqual(atLeast('990'));
  });

  it('the pausing sort is stable and equal to a plain sort', () => {
    const base = table(3701);
    const plain = [...base.rows].sort((a, b) => Number(b.cells['A']) - Number(a.cells['A'])).map((row) => row.rowKey);
    expect(engine.applyQuery(base, { filters: [], sort: [{ col: 'A', dir: 'desc' }] }).order).toEqual(plain);
  });
});

describe('TableQueryBar while the work goes on', () => {
  const bar = (busy: boolean, onCancel: () => void): JSX.Element => (
    <MantineProvider>
      <TableQueryBar slice={table(3)} query={atLeast('5')} onChange={vi.fn()} shown={1} total={3} staleCount={0} onRefresh={vi.fn()} onEscape={vi.fn()} context={{}} busy={busy} onCancel={onCancel} />
    </MantineProvider>
  );

  it('after 150 ms names the work and offers «Cancel»; short work shows nothing; the old numbers are not shown', () => {
    vi.useFakeTimers();
    const onCancel = vi.fn();
    const { rerender } = render(bar(true, onCancel));
    const text = (): string => document.querySelector('[data-tq-count]')?.textContent ?? '';
    act(() => vi.advanceTimersByTime(140));
    expect(text()).toBe('');
    act(() => vi.advanceTimersByTime(20));
    expect(text()).toContain('⟦grid.query.busy (total=3)⟧');
    expect(document.querySelector('[data-tq-live]')?.textContent).toContain('grid.query.busy');
    fireEvent.click(document.querySelector('[data-tq-cancel]') as HTMLElement);
    expect(onCancel).toHaveBeenCalledTimes(1);
    rerender(bar(false, onCancel));
    expect(text()).toBe('⟦grid.query.count (shown=1, total=3)⟧');
  });

  it('Esc cancels from anywhere while busy, and only then', () => {
    const onCancel = vi.fn();
    const { rerender } = render(bar(true, onCancel));
    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(onCancel).toHaveBeenCalledTimes(1);
    rerender(bar(false, onCancel));
    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(onCancel).toHaveBeenCalledTimes(1);
  });
});

describe('what a filter and an edit do not build again', () => {
  it('row models: a row hidden and shown again keeps its model; one the grid wrote into is built anew', () => {
    const base = table(50);
    const rows = createGridRowsCache();
    const all = rows(base);
    rows({ ...base, rows: base.rows.slice(0, 10) });
    all[20]!['A'] = 'typed but not accepted';
    const again = rows(base);
    expect(again[30]).toBe(all[30]);
    expect(again[20]).not.toBe(all[20]);
    expect(again[20]!['A']).not.toBe('typed but not accepted');
  });

  it('totals after edits: corrected by the changed rows, equal to a sum from scratch; the other rows are not read', () => {
    let current = table(3000);
    columnTotals(current);
    for (const value of ['12.5', '', '-3.25', 'n/a', '100000000000000000.0000000000000001', '0']) {
      const at = 1234;
      let reads = 0;
      const next = { ...current, rows: current.rows.map((row, i) => (i === at ? { ...row, cells: { ...row.cells, A: value } } : row)) };
      const watched = next.rows[5]!;
      const cells = watched.cells;
      Object.defineProperty(watched, 'cells', { configurable: true, get: () => ((reads += 1), cells) });
      const carried = columnTotals(next).get('A');
      expect(reads).toBe(0);
      Object.defineProperty(watched, 'cells', { configurable: true, value: cells });
      const scratch = columnTotals({ ...next, columns: [...next.columns] }).get('A');
      expect(carried, value).toEqual(scratch);
      current = next;
    }
  });
});
