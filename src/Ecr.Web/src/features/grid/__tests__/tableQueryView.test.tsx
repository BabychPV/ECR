import { beforeAll, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, renderHook, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { RowDto, TableSliceDto } from '@/api/types';
import { TableQueryBar } from '../TableQueryBar';
import { filterEditorPiece } from '../gridPieces';
import { columnTotals } from '../gridTotals';
import { useTableQueryView } from '../useTableQueryView';
import * as engine from '../tableQuery';
import type { QueryContext, TableQuery } from '../tableQuery';

const column = (code: string, dataType: string, id: number): Record<string, unknown> => ({
  code, dataType, defaultValue: null, displayFormat: null, header: `H-${code}`, id, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: id, unitId: null, unitSymbol: null,
});
const mk = (vals: Record<string, string>): TableSliceDto =>
  ({
    columns: [column('A', 'Decimal', 1), column('N', 'String', 2)],
    rows: Object.entries(vals).map(([rowKey, a], ordinal) => ({ rowKey, rowKind: 'Item', cells: { A: a, N: 'n' + rowKey }, ordinal, isOrphaned: false, label: null, rowVersion: 'v' })) as unknown as RowDto[],
    periodKey: 1, tableInstanceId: 1,
  }) as unknown as TableSliceDto;

const q: TableQuery = { filters: [{ col: 'A', op: 'ge', v: '5' }], sort: [{ col: 'A', dir: 'asc' }] };

// The grid preloads the editor of «+ Filter» when it mounts; here there is only the bar.
beforeAll(async () => {
  await filterEditorPiece.get();
});

describe('useTableQueryView: рядок, що перестав відповідати після правки, лишається (AC-D)', () => {
  it('правка не прибирає й не пересуває рядок до Refresh; нові рядки — внизу; Refresh застосовує наново', () => {
    const ctx: { current: QueryContext } = { current: {} };
    let base = mk({ a: '9', b: '6', c: '1' });
    const { result, rerender } = renderHook(() => useTableQueryView(base, q, ctx, engine));
    expect(result.current.view?.rows.map((r) => r.rowKey)).toEqual(['b', 'a']);

    // користувач змінив b: 6 → 0 (слайс оновлено «на місці»), та й з'явився новий рядок d
    base = mk({ a: '9', b: '0', c: '1', d: '2' });
    rerender();
    expect(result.current.view?.rows.map((r) => r.rowKey)).toEqual(['b', 'a', 'd']);
    expect([...result.current.newKeys]).toEqual(['d']);

    act(() => result.current.refresh());
    expect(result.current.view?.rows.map((r) => r.rowKey)).toEqual(['a']);
  });

  it('без запиту — той самий зріз (жодних копій)', () => {
    const base = mk({ a: '1' });
    const { result } = renderHook(() => useTableQueryView(base, { filters: [], sort: [] }, { current: {} }, engine));
    expect(result.current.view).toBe(base);
  });

  it('вхідний зріз не змінюється (дані, Ordinal, RowKey)', () => {
    const base = mk({ a: '9', b: '6', c: '1' });
    const before = JSON.stringify(base);
    renderHook(() => useTableQueryView(base, q, { current: {} }, engine));
    expect(JSON.stringify(base)).toBe(before);
  });
});

describe('підсумки (Q1): рядок підсумків — за всіма рядками, не за показаними', () => {
  it('сума колонки базового зрізу не залежить від запиту', () => {
    const base = mk({ a: '9', b: '6', c: '1' });
    const all = columnTotals(base).get('A')?.sum;
    const ctx: { current: QueryContext } = { current: {} };
    const { result } = renderHook(() => useTableQueryView(base, q, ctx, engine));
    expect(result.current.view?.rows.length).toBe(2);
    expect(columnTotals(base).get('A')?.sum).toBe(all);
    expect(all).toBe('16');
    expect(columnTotals(result.current.view!).get('A')?.sum).toBe('15'); // сума показаних — окремо, у рядку стану
  });
});

function bar(onChange = vi.fn(), query: TableQuery = { filters: [], sort: [] }, extra: Partial<Parameters<typeof TableQueryBar>[0]> = {}): ReturnType<typeof vi.fn> {
  render(
    <MantineProvider>
      <TableQueryBar slice={mk({ a: '1', b: '2' })} query={query} onChange={onChange} shown={1} total={2} staleCount={0} onRefresh={vi.fn()} onEscape={vi.fn()} context={{}} {...extra} />
    </MantineProvider>,
  );
  return onChange;
}

describe('TableQueryBar: клавіатура й читач екрана', () => {
  it('Ctrl+Shift+L ставить фокус на «+ Filter»; кнопка має aria-haspopup', () => {
    bar();
    fireEvent.keyDown(document, { key: 'L', ctrlKey: true, shiftKey: true });
    expect(document.activeElement).toBe(document.querySelector('[data-tq-add]'));
    expect(document.querySelector('[data-tq-add]')?.getAttribute('aria-haspopup')).toBe('dialog');
  });

  it('Esc у рядку повертає фокус у сітку (onEscape)', () => {
    const onEscape = vi.fn();
    bar(vi.fn(), { filters: [{ col: 'A', op: 'ge', v: '5' }], sort: [] }, { onEscape });
    fireEvent.keyDown(document.querySelector('[data-tq-chip] button') as HTMLElement, { key: 'Escape' });
    expect(onEscape).toHaveBeenCalled();
  });

  it('чип: кнопки редагування й видалення мають доступні назви; видалення й «Очистити все»', () => {
    const onChange = vi.fn();
    bar(onChange, { filters: [{ col: 'A', op: 'ge', v: '5' }], sort: [{ col: 'A', dir: 'desc' }] });
    const buttons = [...document.querySelectorAll('[data-tq-chip] button')];
    expect(buttons[0]?.getAttribute('aria-label')).toContain('grid.query.editChip');
    expect(buttons[1]?.getAttribute('aria-label')).toContain('grid.query.removeChip');
    fireEvent.click(buttons[1] as HTMLElement);
    expect(onChange).toHaveBeenLastCalledWith({ filters: [], sort: [{ col: 'A', dir: 'desc' }] });
    fireEvent.click(document.querySelector('[data-tq-clear]') as HTMLElement);
    expect(onChange).toHaveBeenLastCalledWith({ filters: [], sort: [] });
  });

  it('лічильник «N з M» — aria-live=polite; лише коли запит активний', () => {
    bar(vi.fn(), { filters: [{ col: 'A', op: 'ge', v: '5' }], sort: [] });
    const count = document.querySelector('[data-tq-live]');
    expect(count?.getAttribute('aria-live')).toBe('polite');
    expect(count?.textContent).toContain('grid.query.count');
  });

  it('індикатор «правлений рядок більше не відповідає» з кнопкою Refresh', () => {
    const onRefresh = vi.fn();
    bar(vi.fn(), { filters: [{ col: 'A', op: 'ge', v: '5' }], sort: [] }, { staleCount: 2, onRefresh });
    expect(document.querySelector('[data-tq-stale]')?.textContent).toContain('grid.query.staleMany');
    fireEvent.click(document.querySelector('[data-tq-refresh]') as HTMLElement);
    expect(onRefresh).toHaveBeenCalled();
  });

  it('додавання умови з клавіатури: колонка → оператор → значення → Enter', async () => {
    const onChange = bar();
    fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
    fireEvent.click(await screen.findByText('H-A'));
    fireEvent.change(document.querySelector('[data-tq-value]') as HTMLInputElement, { target: { value: '5' } });
    fireEvent.keyDown(document.querySelector('[data-tq-value]') as HTMLElement, { key: 'Enter' });
    expect(onChange).toHaveBeenCalledWith({ filters: [{ col: 'A', op: 'eq', v: '5' }], sort: [] });
  });
});
