import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

/**
 * fx-head-preview-raw-codes (owner 23.12, document of 6,430 rows): while the table was loading, a person saw «Region 7525», rows «r0001» and another
 * layout; the names came seconds later. The rule: an internal code or a row key is never shown, in any table - a name or a soft «…»; and the first
 * rows stand in the very columns of the whole table, so that nothing moves when it arrives.
 */
interface Column {
  readonly prop?: string; readonly name?: string; readonly size?: number; readonly pin?: string; readonly children?: readonly Column[];
  readonly cellTemplate?: (h: unknown, props: { readonly value: unknown; readonly model: Record<string, unknown>; readonly prop: string }) => unknown;
}
interface GridProps {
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
const sliceOf = (table: Table, rows: number): TableSliceDto =>
  ({
    cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 1, columns: table.columns, headerGroups: table.headerGroups ?? [],
    rows: Array.from({ length: rows }, (_, i) => ({
      rowKey: `r${String(i + 1).padStart(4, '0')}`, ordinal: i + 1, rowKind: 'Dynamic', label: table.labels ? `Pump ${String(i + 1)}` : null, rowVersion: 'AA==',
      cells: table.cells, isOrphaned: false, style: null, defaults: null,
    })),
  }) as unknown as TableSliceDto;

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
const registries = [7, 8].map((id) => ({ id, code: `REG${String(id)}`, name: `Registry ${String(id)}`, nameL10n: { values: { en: 'R' } }, isTemporal: false, kind: 'Registry' }));
const entry = (id: number, display: string): unknown => ({ id, code: display.toUpperCase(), display, validFrom: null, validTo: null, parentEntryId: null });

/** The table is held back until `whole()`, the names of registries and units until `names()`. */
function open(table: Table, navigateTo: { readonly tableDefId: number; readonly rowKey: string; readonly columnCode: string; readonly seq: number } | null = null): { readonly whole: () => void; readonly names: () => void; readonly asked: string[] } {
  let whole = (): void => undefined;
  let names = (): void => undefined;
  const wholeReady = new Promise<void>((resolve) => { whole = resolve; });
  const namesReady = new Promise<void>((resolve) => { names = resolve; });
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    asked.push(url);
    if (url.includes('/tables/1/compact?rows=')) return json({ ...compactSlice(sliceOf(table, 3)), totalRows: 400 });
    if (url.endsWith('/tables/1/compact')) { await wholeReady; return json(compactSlice(sliceOf(table, 400))); }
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
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} periodEnd="2026-09-30" readOnly={false} allowsDynamicRows maxDynamicRows={null} navigateTo={navigateTo} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return { whole, names, asked };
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
const rows = (count: string): Promise<void> => waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset['rows']).toBe(count));

describe('the first rows of a table that is still loading', () => {
  it('her table: a soft placeholder until the names are there, then the names; never 7525, never r0001', async () => {
    const table = open(Hers);
    await rows('3');
    expect(shown()).toMatchObject({ REGION: '…', PLACE: '…', AMOUNT: '5.00' });
    expect(JSON.stringify(shown())).not.toMatch(/7525|7528|r0001/);

    table.names();
    await waitFor(() => expect(shown()).toMatchObject({ REGION: 'Atyrau', PLACE: 'Offshore' }));
    expect(screen.getByTestId('revogrid-stub').dataset['rows'], 'the names do not wait for the whole table').toBe('3');
  });

  it.each([['her table', Hers], ['another one', Other]])('%s: the columns, groups, widths and pins are those of the whole table', async (_name, kind) => {
    const table = open(kind);
    table.names();
    await rows('3');
    await waitFor(() => expect(JSON.stringify(shown())).not.toContain('…'));
    const [first, values] = [layout(grid.columns), shown()];
    expect(flat(grid.columns).some((one) => one.prop === '__rowLabel')).toBe(kind.labels);

    table.whole();
    await rows('400');
    expect(first).toEqual(layout(grid.columns));
    expect(values).toEqual(shown());
  });

  it('another table: unit, yes/no, date, text and an empty registry cell', async () => {
    const table = open(Other);
    await rows('3');
    expect(shown()['UNIT']).toBe('…');
    table.names();
    await waitFor(() => expect(shown()['UNIT']).toBe('kg'));
    expect(shown()).toMatchObject({ NOTE: 'as typed', NOTHING: '' });
    expect(shown()['ACTIVE']).not.toBe('true');
    expect(shown()['DAY']).not.toContain('T00:00');
  });

  it('it says what is loading and that this is a view so far; nothing can be edited, nothing is summed; every registry is asked once', async () => {
    const table = open(Hers);
    await rows('3');
    expect(document.querySelector('[data-slice-head-preview]')?.textContent).toContain('⟦grid.firstRows (shown=3, total=400)⟧');
    expect(grid.readonly).toBe(true);
    expect(grid.pinnedBottomSource ?? []).toEqual([]);
    table.names();
    table.whole();
    await rows('400');
    expect(document.querySelector('[data-slice-head-preview]')).toBeNull();
    expect(grid.readonly).toBe(false);
    const entries = table.asked.filter((url) => /\/entries/.test(url));
    expect(entries.length).toBe(new Set(entries).size);
    expect(entries).toHaveLength(2);
  });

  it('sorting by a header and filling by dragging are refused with a word and change nothing', async () => {
    open(Hers);
    await rows('3');
    const before = JSON.stringify(grid.source);
    grid.onHeaderclick?.({ detail: { prop: 'AMOUNT' } });
    expect(warned).toHaveBeenLastCalledWith('⟦grid.firstRowsWait⟧');
    for (const handler of ['onBeforerangeedit', 'onBeforeedit'] as const) {
      const preventDefault = vi.fn();
      grid[handler]?.({ detail: { data: { 1: { AMOUNT: '9' } }, models: {}, prop: 'AMOUNT', val: '9' }, preventDefault });
      expect(preventDefault, handler).toHaveBeenCalled();
    }
    expect(warned).toHaveBeenCalledTimes(2);
    expect(JSON.stringify(grid.source)).toBe(before);
  });

  it('the buttons stand in their places but cannot act yet; the filter is not offered', async () => {
    const table = open(Hers);
    await rows('3');
    const toolbar = document.querySelector('[data-grid-toolbar]') as HTMLElement;
    expect(toolbar.hasAttribute('inert')).toBe(true);
    expect(toolbar.querySelector('[data-tq-add]')).toBeNull();
    const buttons = toolbar.querySelectorAll('button').length;
    expect(buttons).toBeGreaterThan(3);

    table.whole();
    await rows('400');
    await waitFor(() => expect(toolbar.querySelector('[data-tq-add]')).not.toBeNull());
    expect(toolbar.hasAttribute('inert')).toBe(false);
    expect(toolbar.querySelectorAll('button').length).toBe(buttons);
  });

  it('«go to the cell» of a row that is not there yet waits for the whole table', async () => {
    const table = open(Hers, { tableDefId: 1, rowKey: 'r0300', columnCode: 'AMOUNT', seq: 7 });
    await rows('3');
    expect(grid.source?.some((row) => row['__rowKey'] === 'r0300')).toBe(false);
    table.whole();
    await rows('400');
    // The cell it leads to is marked by its class; before, with three rows, there was nothing to mark and nothing was given up.
    const amount = flat(grid.columns).find((one) => one.prop === 'AMOUNT') as unknown as { readonly cellProperties: (cell: unknown) => { readonly class?: string } };
    const model = grid.source?.find((row) => row['__rowKey'] === 'r0300');
    await waitFor(() => {
      const now = flat(grid.columns).find((one) => one.prop === 'AMOUNT') as unknown as typeof amount;
      expect(JSON.stringify(now.cellProperties({ model, prop: 'AMOUNT' }))).toContain('ecr-cell-nav-target');
    });
  });
});
