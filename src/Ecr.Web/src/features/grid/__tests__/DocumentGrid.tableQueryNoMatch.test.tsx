import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { putPendingEdit, resetPending } from '@/features/grid/pendingStore';
import { DocumentGrid } from '@/features/grid/DocumentGrid';

/**
 * AC-0 (copy of live, 22.12): a filter that matches nothing must not take the filter bar away. In a fixed table the grid
 * showed «This table has no rows for the selected period» and the filter could not be cleared, not even by a reload
 * (it lives in `sessionStorage`). Rule for every table kind: the bar stays, the message names the filter, a button clears it.
 */

type Source = readonly { __rowKey?: string }[];
type Col = { readonly prop?: unknown };

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { source?: Source; columns?: readonly Col[] }) => (
    <div
      data-testid="revogrid-stub"
      data-order={(props.source ?? []).map((r) => r.__rowKey).join(',')}
      data-columns={(props.columns ?? []).map((c) => String(c.prop)).join(',')}
    />
  ),
}));

function column(code: string, dataType: string, id: number): Record<string, unknown> {
  return {
    code, dataType, defaultValue: null, displayFormat: null, header: `H-${code}`, id, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: id, unitId: null, unitSymbol: null,
  };
}

const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202610, tableInstanceId: 1,
  columns: [column('A', 'Decimal', 1), column('N', 'String', 2)],
  rows: [['r1', '5', 'x'], ['r2', '1', 'y'], ['r3', '9', 'x'], ['r4', '3', 'z']].map(([rowKey, a, n], ordinal) => ({
    cells: { A: a, N: n }, isOrphaned: false, label: null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1',
  })),
  formulaOverride: null,
} as unknown as TableSliceDto;

const fetchMock = vi.fn(async () => new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } }));
let client: QueryClient;

function show(allowsDynamicRows: boolean, body: unknown = slice, maxDynamicRows: number | null = null): void {
  fetchMock.mockImplementation(async () => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
  vi.stubGlobal('fetch', fetchMock);
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202610} readOnly={false} allowsDynamicRows={allowsDynamicRows} maxDynamicRows={maxDynamicRows} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const order = (): string => screen.getByTestId('revogrid-stub').getAttribute('data-order') ?? '';

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  fetchMock.mockClear();
  window.sessionStorage.clear();
  window.history.replaceState(null, '', '/');
});

const rowsOf = (list: readonly (readonly [string, string, string, string | null])[]): unknown => ({
  ...slice,
  rows: list.map(([rowKey, rowKind, a, parentRowKey], ordinal) => ({
    cells: { A: a, N: 'x' }, isOrphaned: false, label: null, ordinal, rowKey, rowKind, parentRowKey, rowVersion: 'v1',
  })),
});
const grouped = rowsOf([['g', 'Group', '', null], ['r1', 'Item', '5', 'g'], ['r2', 'Item', '1', 'g'], ['b', 'Balance', '6', null], ['note', 'Note', '', null]]);
const large = rowsOf(Array.from({ length: 3000 }, (_, i) => [`r${String(i)}`, 'Item', String(i % 50), null] as const));

const stored = (v: string, op = 'ge'): void =>
  window.sessionStorage.setItem('ecr.tq.77', JSON.stringify({ filters: [{ col: 'A', op, v }], sort: [{ col: 'A', dir: 'desc' }] }));
const noMatch = (): HTMLElement | null => document.querySelector('[data-tq-no-match]');

async function addFilter(v: string): Promise<void> {
  fireEvent.click(await waitFor(() => { const el = document.querySelector('[data-tq-add]'); expect(el).not.toBeNull(); return el as HTMLElement; }));
  fireEvent.click(await screen.findByText('H-A'));
  fireEvent.change((await waitFor(() => { const el = document.querySelector('[data-tq-operator]'); expect(el).not.toBeNull(); return el; })) as HTMLSelectElement, { target: { value: 'ge' } });
  fireEvent.change(document.querySelector('[data-tq-value]') as HTMLInputElement, { target: { value: v } });
  fireEvent.click(document.querySelector('[data-tq-apply]') as HTMLElement);
}

const kinds: readonly (readonly [string, boolean, unknown])[] = [
  ['fixed rows', false, slice],
  ['added rows', true, slice],
  ['grouped fixed rows with balance and note', false, grouped],
  ['large fixed table', false, large],
];

describe('DocumentGrid: a filter that matches nothing', () => {
  it.each(kinds)('%s: the bar and the condition stay, the message names the filter, the button clears it', async (_name, dynamic, body) => {
    show(dynamic, body);
    await waitFor(() => expect(order()).toContain('r1'));
    const all = order();
    await addFilter('100');
    await waitFor(() => expect(noMatch()).not.toBeNull());

    expect(noMatch()?.textContent).toContain('⟦grid.query.noMatch⟧');
    expect(noMatch()?.getAttribute('role')).toBe('status');
    expect(document.querySelector('[data-table-query-bar] [data-tq-chip]')).not.toBeNull();
    expect(document.querySelector('[data-tq-clear]')).not.toBeNull();
    expect(screen.queryByText('⟦grid.emptyFixedTable⟧')).toBeNull();
    expect(screen.queryByText('⟦grid.noRowsYet⟧')).toBeNull();

    fireEvent.click(document.querySelector('[data-tq-no-match-clear]') as HTMLElement);
    await waitFor(() => expect(order()).toBe(all));
    expect(noMatch()).toBeNull();
    expect(document.activeElement).toBe(document.querySelector('[data-tq-add]')); // focus is not lost with the button
  });

  it.each(kinds)('%s: the same after a reload (the filter comes from the session); the sort is kept', async (_name, dynamic, body) => {
    stored('100');
    show(dynamic, body);
    await waitFor(() => expect(noMatch()).not.toBeNull());
    expect(document.querySelector('[data-table-query-bar] [data-tq-chip]')).not.toBeNull();
    fireEvent.click(document.querySelector('[data-tq-no-match-clear]') as HTMLElement);
    await waitFor(() => expect(order()).toContain('r1'));
    expect(JSON.parse(window.sessionStorage.getItem('ecr.tq.77') ?? '{}')).toEqual({ filters: [], sort: [{ col: 'A', dir: 'desc' }] });
  });

  it('a table that really has no rows still says so, also with a filter kept in the session', async () => {
    stored('1');
    show(false, rowsOf([]));
    expect(await screen.findByText('⟦grid.emptyFixedTable⟧')).toBeTruthy();
    expect(noMatch()).toBeNull();
  });

  it('a table with added rows and none yet: «no rows yet», not «no match»', async () => {
    stored('1');
    show(true, rowsOf([]));
    expect(await screen.findByText('⟦grid.noRowsYet⟧')).toBeTruthy();
    expect(noMatch()).toBeNull();
  });

  it('the last matching row is edited: it stays marked, and after Refresh the bar and the message are there', async () => {
    stored('9');
    show(false);
    await waitFor(() => expect(order()).toBe('r3'));
    act(() => { putPendingEdit(1, 202610, { rowKey: 'r3', columnCode: 'A', value: '2', isEmpty: false, baseVersion: 'v1' }); });
    const refresh = await waitFor(() => { const el = document.querySelector('[data-tq-refresh]'); expect(el).not.toBeNull(); return el as HTMLElement; });
    expect(order()).toBe('r3');
    expect(noMatch()).toBeNull();
    fireEvent.click(refresh);
    await waitFor(() => expect(noMatch()).not.toBeNull());
    expect(document.querySelector('[data-table-query-bar] [data-tq-chip]')).not.toBeNull();
  });

  it.each([['100', ''], ['9', 'r3']])('A >= %s: the row label column stays when no shown row has a label', async (v, shown) => {
    const labelled = { ...slice, rows: slice.rows.map((row) => ({ ...row, label: row.rowKey === 'r3' ? null : `L-${row.rowKey}` })) };
    stored(v);
    show(false, labelled);
    await waitFor(() => { expect(document.querySelector('[data-tq-count]')).not.toBeNull(); expect(order()).toBe(shown); });
    expect(screen.getByTestId('revogrid-stub').getAttribute('data-columns')).toBe('__rowLabel,A,N');
  });

  it('the row limit counts the rows of the table, not the shown ones', async () => {
    stored('100');
    show(true, slice, 4);
    await waitFor(() => expect(noMatch()).not.toBeNull());
    expect((screen.getByText('⟦grid.addRow⟧').closest('button') as HTMLButtonElement).disabled).toBe(true);
  });

  it('«+ Filter» stands in the grid toolbar; without a condition there is no second row, with one its height is reserved at once', async () => {
    show(false);
    await waitFor(() => expect(order()).toContain('r1'));
    await waitFor(() => expect(document.querySelector('[data-grid-toolbar] [data-tq-add]')).not.toBeNull());
    const rows = document.querySelector('[data-tq-rows]') as HTMLElement;
    expect(rows.childElementCount).toBe(0);
    expect(rows.hasAttribute('data-reserved')).toBe(false);
    expect(document.querySelector('[data-tq-live]')?.textContent).toBe('');

    await addFilter('5');
    await waitFor(() => expect(rows.querySelector('[data-table-query-bar] [data-tq-chip]')).not.toBeNull());
    expect(rows.hasAttribute('data-reserved')).toBe(true);
    expect(document.querySelector('[data-tq-live]')?.textContent).toContain('grid.query.count');

    fireEvent.click(document.querySelector('[data-tq-clear]') as HTMLElement);
    await waitFor(() => expect(rows.childElementCount).toBe(0));
    expect(rows.hasAttribute('data-reserved')).toBe(false);
    expect(document.activeElement).toBe(document.querySelector('[data-tq-add]'));
  });
});
