import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingSlice, resetPending } from '../pendingStore';
import { requestCellNavigation, useCellNavigation } from '../cellNavigation';
import { QuietMs } from '../loadingRowGuard';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

/**
 * fx-head-preview-raw-codes (owner 23.12, document of 6,430 rows): while the table was loading, a person saw «Region 7525», rows «r0001» and another
 * layout; the names came seconds later. The rule: an internal code or a row key is never shown, in any table - a name or a soft «…»; and the first
 * rows stand in the very columns of the whole table, so that nothing moves when the rest arrives.
 *
 * ✎ Paging (DESIGN-doc-server-paging): the grid has the length of the whole table from the start, rows that are not read yet are grey. What was
 * «only the first rows are there» is now a grey ROW: nothing acts on it, an attempt says why, and nothing typed for it lands when it arrives.
 */
interface Column {
  readonly prop?: string; readonly name?: string; readonly size?: number; readonly pin?: string; readonly children?: readonly Column[];
  readonly cellProperties?: (cell: unknown) => unknown;
  readonly cellTemplate?: (h: unknown, props: { readonly value: unknown; readonly model: Record<string, unknown>; readonly prop: string }) => unknown;
}
interface GridProps {
  readonly onViewportscroll?: (event: unknown) => void; readonly rowSize?: number;
  readonly onHeaderclick?: (event: unknown) => void; readonly onBeforerangeedit?: (event: unknown) => void; readonly onBeforeedit?: (event: unknown) => void;
  readonly readonly?: boolean; readonly source?: readonly Record<string, unknown>[]; readonly columns?: readonly Column[]; readonly pinnedBottomSource?: readonly unknown[] }
let grid: GridProps = {};
const warned = vi.hoisted(() => vi.fn());
vi.mock('@/shared/ui/notify', async () => ({ ...(await vi.importActual<typeof import('@/shared/ui/notify')>('@/shared/ui/notify')), showWarning: warned }));
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: GridProps) => {
    grid = props;

    return <div data-testid="revogrid-stub" data-rows={String(props.source?.length ?? 0)} />;
  },
}));

afterEach(() => {
  cleanup();
  forgetAsOfRequired();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  window.sessionStorage.clear(); // the sort of a table is kept there and in the address
  window.history.replaceState(null, '', '/');
  warned.mockClear();
  grid = {};
});

const column = (code: string, dataType: string, more: Record<string, unknown> = {}): Record<string, unknown> => ({
  id: code.length + code.charCodeAt(0), code, header: `Head ${code}`, dataType, defaultValue: null, displayFormat: null, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null, ...more,
});
interface Table { readonly columns: readonly Record<string, unknown>[]; readonly cells: Record<string, unknown>; readonly labels: boolean; readonly headerGroups?: unknown[] }
/** Her table: registries, header groups, rows without names. */
const Hers: Table = {
  columns: [
    column('REGION', 'Lookup', { lookupRegistryDefId: 7, headerGroupId: 1, widthPx: 143 }), column('PLACE', 'Lookup', { lookupRegistryDefId: 8, headerGroupId: 1 }),
    column('AMOUNT', 'Decimal', { scale: 2, unitId: 3, unitSymbol: 't' }),
  ],
  cells: { REGION: 7525, PLACE: 7528, AMOUNT: '5.0000000000' },
  labels: false,
  headerGroups: [{ id: 1, code: 'G', parentId: null, ordinal: 1, label: 'Where' }],
};
/** Another one: every other kind of value, rows with names. */
const Other: Table = {
  columns: [column('UNIT', 'Unit'), column('ACTIVE', 'Bool'), column('DAY', 'Date'), column('NOTE', 'String'), column('NOTHING', 'Lookup', { lookupRegistryDefId: 7 })],
  cells: { UNIT: 41, ACTIVE: true, DAY: '2026-03-05T00:00:00', NOTE: 'as typed', NOTHING: null },
  labels: true,
};
const Total = 400;
const PageRows = 40;
const sliceOf = (table: Table, rows: number, from = 0): TableSliceDto =>
  ({
    cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 1, columns: table.columns, headerGroups: table.headerGroups ?? [],
    rows: Array.from({ length: rows }, (_, n) => from + n).map((i) => ({
      rowKey: `r${String(i + 1).padStart(4, '0')}`, ordinal: i + 1, rowKind: 'Dynamic', label: table.labels ? `Pump ${String(i + 1)}` : null, rowVersion: 'AA==',
      cells: table.cells, isOrphaned: false, style: null, defaults: null,
    })),
  }) as unknown as TableSliceDto;

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
const registries = [7, 8].map((id) => ({ id, code: `REG${String(id)}`, name: `Registry ${String(id)}`, nameL10n: { values: { en: 'R' } }, isTemporal: false, kind: 'Registry' }));
const entry = (id: number, display: string): unknown => ({ id, code: display.toUpperCase(), display, validFrom: null, validTo: null, parentEntryId: null });

/** The table with the jumps of the application: a finished one leaves the store (`SheetTables`). */
function Sheet({ readOnly }: { readonly readOnly: boolean }): JSX.Element {
  const navigateTo = useCellNavigation();

  return <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} periodEnd="2026-09-30" readOnly={readOnly} allowsDynamicRows maxDynamicRows={null} navigateTo={navigateTo} />;
}

/** The rows after the first page are held back until `rest()`, the names of registries and units until `names()`. */
function open(table: Table, readOnly = false): { readonly rest: () => void; readonly names: () => void; readonly asked: string[] } {
  let rest = (): void => undefined;
  let names = (): void => undefined;
  const restReady = new Promise<void>((resolve) => { rest = resolve; });
  const namesReady = new Promise<void>((resolve) => { names = resolve; });
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    asked.push(url);
    const rowset = { totalRows: Total, rowsetToken: 't1' };
    const pageOf = (from: number, count: number): unknown => { const page = compactSlice(sliceOf(table, count, from)); return { ...page, slice: { ...page.slice, columns: [] } }; };
    if (url.includes('/tables/1/compact?rows=')) {
      return json({ ...compactSlice(sliceOf(table, PageRows)), ...rowset, hasRowLabels: table.labels, paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
    }
    const page = /\/tables\/1\/rows\?from=(\d+)&count=(\d+)/.exec(url);
    if (page !== null) {
      await restReady;
      const from = Number(page[1]);

      return json({ from, page: pageOf(from, Math.min(Number(page[2]), Total - from)), ...rowset, rowsetChanged: false });
    }
    if (url.endsWith('/rows/by-keys')) {
      await restReady;
      const from = Number((JSON.parse(String(init?.body)) as { rowKeys: string[] }).rowKeys[0]?.slice(1)) - 1;

      return json({ from, page: pageOf(from, 1), ...rowset, rowsetChanged: false });
    }
    if (url.endsWith('/tables/1/query')) return new Promise<Response>(() => undefined);
    if (url.endsWith('/tables/1/totals')) { await restReady; return json({ columns: { AMOUNT: { sum: '2000', count: Total } }, watermark: 'AAAAAAAAAAk=', ...rowset }); }
    if (/\/registries\/REG7\/entries\/names\?ids=7999/.test(url)) return json([{ id: 7999, code: 'OLD', displayL10n: { values: { en: 'Old field' } }, validFrom: null, validTo: '2020-01-01' }]);
    if (/\/registries\/REG7\/entries/.test(url)) { await namesReady; return json([entry(7525, 'Atyrau')]); }
    if (/\/registries\/REG8\/entries/.test(url)) { await namesReady; return json([entry(7528, 'Offshore')]); }
    if (/\/units$/.test(url)) { await namesReady; return json([{ id: 41, code: 'kg', dimensionCode: 'M' }]); }
    if (url.includes('/me/preferences')) return json([]);
    if (/\/me$/.test(url)) return json({ userId: 1, userName: 'a', language: 'en', permissions: ['Registry.View'], denies: [], grants: {}, mustChangePassword: false, isSimulation: false });
    if (/registries|lookup-targets/.test(url)) return json(registries);

    return json([]);
  }));
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <Sheet readOnly={readOnly} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return { rest, names, asked };
}

const flat = (columns: readonly Column[] = []): Column[] => columns.flatMap((one) => (one.children === undefined ? [one] : flat(one.children)));
const text = (node: unknown): string => (node === null || node === undefined ? '' : typeof node === 'object' ? JSON.stringify(node) : String(node));
/** What the first row shows, column by column. */
const shown = (): Record<string, string> => {
  const model = grid.source?.[0] ?? {};

  return Object.fromEntries(flat(grid.columns).map((one) => {
    const value = model[one.prop ?? ''];

    return [one.prop ?? '', one.cellTemplate === undefined ? text(value) : text(one.cellTemplate(() => null, { value, model, prop: one.prop ?? '' }))];
  }));
};
/** Everything of a column that decides where it stands. */
const layout = (columns: readonly Column[] = []): unknown[] =>
  columns.map((one) => ({ prop: one.prop, name: one.name, size: one.size, pin: one.pin, ...(one.children === undefined ? {} : { children: layout(one.children) }) }));
/** How many rows of the grid are read. */
const read = (): number => (grid.source ?? []).filter((row) => row['__rowKey'] !== '').length;
/** The first page is on the screen, and the grid has the length of the whole table. */
const opened = async (): Promise<void> => {
  await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset['rows']).toBe(String(Total)));
  expect(read()).toBe(PageRows);
};
/** The grid is scrolled so that this row is in view. */
const scrollTo = (row: number): void =>
  act(() => grid.onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: row * (grid.rowSize ?? 0) } })));
const cellOf = (row: number, code: string): string =>
  JSON.stringify(flat(grid.columns).find((one) => one.prop === code)?.cellProperties?.({ model: grid.source?.[row], prop: code }));
/** RevoGrid tells its selection by events on its container (`selection.ts`). */
const select = (from: number, to = from, x = 2): void => {
  const node = screen.getByTestId('revogrid-stub');
  const at = (y: number): { x: number; y: number } => ({ x, y });
  node.dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: at(from), end: at(to) } }));
  if (to !== from) node.dispatchEvent(new CustomEvent('setrange', { bubbles: true, detail: { type: 'rgRow', x, x1: x, y: from, y1: to } }));
};

describe('the first rows of a table that is still loading', () => {
  it('her table: a soft placeholder until the names are there, then the names; never 7525, never r0001', async () => {
    const table = open(Hers);
    await opened();
    expect(shown()).toMatchObject({ REGION: '…', PLACE: '…', AMOUNT: '5.00' });
    expect(JSON.stringify(shown())).not.toMatch(/7525|7528|r0001/);

    table.names();
    await waitFor(() => expect(shown()).toMatchObject({ REGION: 'Atyrau', PLACE: 'Offshore' }));
    expect(read(), 'the names do not wait for the rest of the table').toBe(PageRows);
  });

  it('a row that is not read yet shows no value, no code and no key, and says that it is loading', async () => {
    const table = open(Other);
    table.names();
    await opened();
    const grey = grid.source?.[Total - 1] ?? {};
    for (const one of flat(grid.columns)) {
      const value = grey[one.prop ?? ''];
      const drawn = one.cellTemplate === undefined ? text(value) : text(one.cellTemplate(() => null, { value, model: grey, prop: one.prop ?? '' }));
      expect(drawn, one.prop).toMatch(/^(null)?$/);
    }
    expect(cellOf(Total - 1, 'NOTE')).toContain('grid.rowLoading');
  });

  it.each([['her table', Hers], ['another one', Other]])('%s: the columns, groups, widths and pins are those of the whole table', async (_name, kind) => {
    const table = open(kind);
    table.names();
    await opened();
    await waitFor(() => expect(JSON.stringify(shown())).not.toContain('…'));
    const [first, values] = [layout(grid.columns), shown()];
    expect(flat(grid.columns).some((one) => one.prop === '__rowLabel')).toBe(kind.labels);

    table.rest();
    scrollTo(Total - 1);
    await waitFor(() => expect(grid.source?.[Total - 1]?.['__rowKey']).toBe('r0400'));
    expect(first).toEqual(layout(grid.columns));
    expect(values).toEqual(shown());
  });

  it('another table: unit, yes/no, date, text and an empty registry cell', async () => {
    const table = open(Other);
    await opened();
    expect(shown()['UNIT']).toBe('…');
    table.names();
    await waitFor(() => expect(shown()['UNIT']).toBe('kg'));
    expect(shown()).toMatchObject({ NOTE: 'as typed', NOTHING: '' });
    expect(shown()['ACTIVE']).not.toBe('true');
    expect(shown()['DAY']).not.toContain('T00:00');
  });

  it('no total is a sum of the rows read so far, and its place says so; every registry is asked once', async () => {
    const table = open(Hers);
    await opened();
    expect(grid.pinnedBottomSource).toHaveLength(1);
    expect(grid.pinnedBottomSource).toEqual([expect.objectContaining({ AMOUNT: '' })]);
    expect(JSON.stringify(grid.pinnedBottomSource)).toContain('grid.totalsLoading');
    table.names();
    table.rest();
    await waitFor(() => expect(grid.pinnedBottomSource).toEqual([expect.objectContaining({ AMOUNT: '2000' })]));
    expect(JSON.stringify(grid.pinnedBottomSource)).not.toContain('grid.totalsLoading');
    const entries = table.asked.filter((url) => /\/entries/.test(url));
    expect(entries.length).toBe(new Set(entries).size);
    expect(entries).toHaveLength(2);
  });

  it('a kept filter by a value that stands in no row read so far: its name is asked for, the mark never shows 7999', async () => {
    window.sessionStorage.setItem('ecr.tq.1', JSON.stringify({ filters: [{ col: 'REGION', op: 'in', vs: ['7999'] }], sort: [] }));
    const table = open(Hers);
    await opened();
    const mark = (): string => document.querySelector('[data-tq-chip="REGION"]')?.textContent ?? '';
    await waitFor(() => expect(mark()).toContain('…'));
    expect(mark()).not.toContain('7999');
    table.names();
    await waitFor(() => expect(mark()).toContain('Old field'));
  });

  it('sorting by a header asks the server for the order of the whole table and never sorts the rows read so far', async () => {
    const table = open(Hers);
    await opened();
    const before = JSON.stringify(grid.source);
    act(() => grid.onHeaderclick?.({ detail: { prop: 'AMOUNT' } }));
    await waitFor(() => expect(table.asked.filter((url) => url.endsWith('/tables/1/query'))).toHaveLength(1));
    expect(JSON.stringify(grid.source)).toBe(before);
  });

  it('a fill or a Delete over several cells that reaches a row not read yet is refused whole, with a word', async () => {
    open(Hers);
    await opened();
    const before = JSON.stringify(grid.source);
    const preventDefault = vi.fn();
    const [last, grey] = [PageRows - 1, PageRows];
    grid.onBeforerangeedit?.({
      detail: { data: { [last]: { AMOUNT: '9' }, [grey]: { AMOUNT: '9' } }, models: { [last]: grid.source?.[last], [grey]: grid.source?.[grey] } }, preventDefault,
    });
    expect(preventDefault).toHaveBeenCalled();
    expect(warned.mock.calls).toEqual([['⟦grid.rowLoading⟧']]);
    expect(JSON.stringify(grid.source)).toBe(before);
    expect(pendingSlice(1, 202609).size).toBe(0);
  });

  it('typing into a row not read yet is refused with a word, and its rest does not land when the row arrives', async () => {
    const table = open(Hers);
    await opened();
    const node = screen.getByTestId('revogrid-stub');
    const key = (name: string): boolean => fireEvent.keyDown(node, { key: name });
    select(PageRows + 5);
    expect(key('8')).toBe(false);
    expect(warned.mock.calls).toEqual([['⟦grid.rowLoading⟧']]);

    table.rest();
    // Typing goes on until the row is there, and a little longer.
    await waitFor(() => { expect(key('5')).toBe(false); expect(grid.source?.[PageRows + 5]?.['__rowKey']).toBe('r0046'); });
    expect(key('1')).toBe(false);

    await new Promise((resolve) => setTimeout(resolve, QuietMs + 50));
    expect(key('9')).toBe(true);
    expect(pendingSlice(1, 202609).size).toBe(0);
  });

  it('on a read-only table a row not read yet promises nothing: the key is not refused with «you can change it»', async () => {
    open(Hers, true);
    await opened();
    select(PageRows + 5);
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key: '8' });
    expect(warned).not.toHaveBeenCalled();
  });

  it('a copy that reaches rows or totals not read yet never gives empty cells: it reads them first (`DocumentGrid.unreadRows.test.tsx`); what is here is copied at once', async () => {
    const table = open(Hers);
    await opened();
    const node = screen.getByTestId('revogrid-stub');
    const setData = vi.fn();
    const copy = (): boolean => fireEvent.copy(node, { clipboardData: { setData } });
    select(PageRows - 2, PageRows + 1);
    expect(copy()).toBe(false);
    expect(setData).not.toHaveBeenCalled();
    await waitFor(() => expect(document.querySelector('[data-copy-loading]')?.textContent).toContain('grid.copyLoading'));

    node.dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { rowType: 'rowPinEnd', colType: 'rgCol', focus: { x: 2, y: 0 }, end: { x: 2, y: 0 } } }));
    copy();
    expect(setData).not.toHaveBeenCalled();
    await waitFor(() => expect(document.querySelector('[data-copy-loading]')?.textContent).toContain('grid.copyTotalsLoading'));

    select(0, 1);
    copy();
    expect(setData).toHaveBeenLastCalledWith('text/plain', '5\n5\n');

    table.rest();
    await waitFor(() => expect(grid.source?.[PageRows + 1]?.['__rowKey']).toBe('r0042'));
    select(PageRows - 2, PageRows + 1);
    copy();
    expect(setData).toHaveBeenLastCalledWith('text/plain', '5\n5\n5\n5\n');
  });

  it('the buttons stand in their places and stay there when the rest arrives; the filter is offered at once, over the whole table', async () => {
    const table = open(Hers);
    await opened();
    const toolbar = document.querySelector('[data-grid-toolbar]') as HTMLElement;
    await waitFor(() => expect(toolbar.querySelector('[data-tq-add]')).not.toBeNull());
    expect(toolbar.hasAttribute('inert')).toBe(false);
    const buttons = toolbar.querySelectorAll('button').length;
    expect(buttons).toBeGreaterThan(3);

    table.rest();
    await waitFor(() => expect(read()).toBeGreaterThan(PageRows));
    expect(toolbar.querySelectorAll('button').length).toBe(buttons);
  });

  it('«go to the cell» of a row that is not there yet waits for it', async () => {
    const table = open(Hers);
    await opened();
    act(() => requestCellNavigation({ tableDefId: 1, rowKey: 'r0300', columnCode: 'AMOUNT' }));
    expect(grid.source?.some((row) => row['__rowKey'] === 'r0300')).toBe(false);
    expect(warned).not.toHaveBeenCalled();
    table.rest();
    scrollTo(299);
    await waitFor(() => expect(grid.source?.[299]?.['__rowKey']).toBe('r0300'));
    // The cell it leads to is marked by its class; before, there was nothing to mark and nothing was given up.
    await waitFor(() => expect(cellOf(299, 'AMOUNT')).toContain('ecr-cell-nav-target'));
    expect(warned).not.toHaveBeenCalled();
  });
});
