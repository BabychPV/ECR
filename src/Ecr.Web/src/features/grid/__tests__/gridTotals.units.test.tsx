import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { NoLocalFlags } from '../cellState';
import { DocumentGrid, gridColumns } from '../DocumentGrid';
import { resetFocus } from '../focusStore';
import { columnTotals, TotalsRowKey, type ColumnTotal } from '../gridTotals';
import { resetPending } from '../pendingStore';
import { trackSelection } from '../selection';
import { compactSlice, expandCompactSlice } from '../sliceFetch';
import { ShownSum } from '../statusSums';

/**
 * E06: the rows of one column have different units - the table shows one total for each unit, in the order the units first appear, and
 * never their sum. The unit is that of the cell in the unit column beside the number, else that of the template row. Invented data only.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { pinnedBottomSource?: unknown[] }) => (
    <div data-testid="revogrid-stub" data-pinned-bottom={JSON.stringify(props.pinnedBottomSource ?? null)} />
  ),
}));

const column = (id: number, code: string, more: Record<string, unknown> = {}): ColumnDto =>
  ({
    id, code, header: code, dataType: 'Decimal', ordinal: id, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
    displayFormat: null, defaultValue: null, lookupRegistryDefId: null, unitId: null, unitSymbol: null, ...more,
  }) as ColumnDto;

const row = (rowKey: string, cells: Record<string, unknown>, unitId?: number): RowDto =>
  ({ rowKey, ordinal: 1, rowKind: 'Item', label: null, rowVersion: 'v1', isOrphaned: false, cells, ...(unitId === undefined ? {} : { unitId }) }) as RowDto;

const Columns = [column(1, 'QTY', { unitColumnCode: 'UOM' }), column(2, 'UOM', { dataType: 'Unit' }), column(3, 'OWN', { unitId: 7, unitSymbol: 'own' })];
const Rows = [
  row('r1', { QTY: '10', UOM: 7, OWN: '1' }),
  row('r2', { QTY: '5', UOM: 4, OWN: '1' }),
  row('r3', { QTY: '2.5', UOM: 7, OWN: '1' }),
];

const slice = (columns: readonly ColumnDto[] = Columns, rows: readonly RowDto[] = Rows): TableSliceDto =>
  ({ cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 1, columns: [...columns], rows: [...rows] }) as TableSliceDto;

/** The totals by unit; loose, because a build without them has no such field. */
const unitsOf = (total: ColumnTotal | undefined): unknown => (total as { units?: unknown } | undefined)?.units;
const edit = (rowKey: string, columnCode: string, value: unknown) => new Map([[`${rowKey}:${columnCode}`, { rowKey, columnCode, value }]]);

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetFocus();
  vi.unstubAllGlobals();
});

describe('E06: one total for each unit', () => {
  it('the unit cell beside the number: a total for each unit, in the order they first appear; a column with one unit as before', () => {
    const totals = columnTotals(slice());

    expect(unitsOf(totals.get('QTY'))).toEqual([{ unitId: 7, sum: '12.5', count: 2 }, { unitId: 4, sum: '5', count: 1 }]);
    expect(totals.get('OWN')).toEqual({ sum: '3', count: 3 });
  });

  it('the unit of the template row counts where no unit cell says another; rows without a unit have a total of their own', () => {
    const plain = [column(1, 'QTY')];
    expect(unitsOf(columnTotals(slice(plain, [row('a', { QTY: '1' }, 4), row('b', { QTY: '2' }), row('c', { QTY: '3' }, 4)])).get('QTY')))
      .toEqual([{ unitId: 4, sum: '4', count: 2 }, { unitId: null, sum: '2', count: 1 }]);
    expect(unitsOf(columnTotals(slice(Columns, [row('a', { QTY: '1', UOM: 7 }, 4), row('b', { QTY: '2' }, 4)])).get('QTY')))
      .toEqual([{ unitId: 7, sum: '1', count: 1 }, { unitId: 4, sum: '2', count: 1 }]);
  });

  it('no unit known, or the same one in every row: one total, as before', () => {
    for (const unit of [null, 7]) {
      expect(columnTotals(slice(Columns, [row('a', { QTY: '1', UOM: unit }), row('b', { QTY: '2', UOM: unit })])).get('QTY')).toEqual({ sum: '3', count: 2 });
    }
  });

  it('a unit chosen now moves its number to the total of that unit; a cleared one to the rows without a unit', () => {
    expect(unitsOf(columnTotals(slice(), { pending: edit('r3', 'UOM', 4) }).get('QTY')))
      .toEqual([{ unitId: 7, sum: '10', count: 1 }, { unitId: 4, sum: '7.5', count: 2 }]);
    expect(unitsOf(columnTotals(slice(), { pending: edit('r3', 'UOM', null) }).get('QTY')))
      .toEqual([{ unitId: 7, sum: '10', count: 1 }, { unitId: 4, sum: '5', count: 1 }, { unitId: null, sum: '2.5', count: 1 }]);
  });

  it('the grid gets a row of totals for each unit; a switched off total has none', async () => {
    const show = (columns: readonly ColumnDto[]) => {
      vi.stubGlobal('fetch', vi.fn(async (url: unknown) =>
        new Response(JSON.stringify(String(url).includes('/units') ? [{ id: 7, code: 'u7' }, { id: 4, code: 'u4' }] : slice(columns)), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        })));
      return render(
        <MantineProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
          </QueryClientProvider>
        </MantineProvider>,
      );
    };
    const pinned = (): Record<string, unknown>[] =>
      JSON.parse(screen.getByTestId('revogrid-stub').dataset['pinnedBottom'] ?? 'null') as Record<string, unknown>[];

    const first = show(Columns);
    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinned().map((totals) => [totals['QTY'], totals['OWN']])).toEqual([['12.5', '3'], ['5', '']]));
    first.unmount();

    show([{ ...Columns[0], showTotal: false } as ColumnDto, ...Columns.slice(1)]);
    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinned().map((totals) => [totals['QTY'], totals['OWN']])).toEqual([['', '3']]));
  });

  it('the total says its unit and how many cells it is made of, without the warning about a column with no unit', () => {
    const totals = new Map([['QTY', {
      sum: '17.5', count: 3, units: [{ unitId: 7, sum: '12.5', count: 2 }, { unitId: 4, sum: '5', count: 1 }],
    } as ColumnTotal]]);
    const columns = gridColumns(slice(), false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map() }, new Map(), new Map(), totals, new Set(),
      [{ id: 7, code: 'u7' }, { id: 4, code: 'u4' }] as never);
    const drawn = columns.find((item) => item.prop === 'QTY') as unknown as {
      cellTemplate: (h: unknown, at: unknown) => string; cellProperties: (at: unknown) => { title?: string };
    };
    const second = { __rowKey: TotalsRowKey, __totalsAt: 1, QTY: '5' };

    expect(drawn.cellTemplate(null, { value: '12.5', model: { __rowKey: TotalsRowKey, QTY: '12.5' } })).toBe('12.5 u7');
    expect(drawn.cellTemplate(null, { value: '5', model: second })).toBe('5 u4');
    expect(drawn.cellTemplate(null, { value: '5', model: { __rowKey: 'r2', QTY: '5' } })).toBe('5');
    expect(drawn.cellProperties({ model: second }).title).not.toContain('grid.totalsNoUnitHint');
  });

  it('the line of a filter under the table names a sum for each unit', () => {
    const Shown = ShownSum as unknown as (props: Record<string, unknown>) => React.JSX.Element;
    render(
      <MantineProvider>
        <Shown view={slice()} query={{ filters: [{ col: 'QTY' }], sort: [] }} result={{ matched: 3, total: 3 }} totals={null} overlay={{}}
          unitName={(id: number) => `u${String(id)}`} />
      </MantineProvider>,
    );

    expect(screen.getByTestId('grid-status-shown-sum').textContent).toContain('12.5 u7 · 5 u4');
  });

  it('the second row of totals is told from the first one when it is selected (what is copied)', () => {
    const container = document.createElement('div');
    const onTotals = vi.fn();
    const stop = trackSelection(container, vi.fn(), () => 0, onTotals);

    container.dispatchEvent(new CustomEvent('setrange', { bubbles: true, detail: { type: 'rowPinEnd', colType: 'rgCol', x: 1, y: 1, x1: 1, y1: 0 } }));
    expect(onTotals).toHaveBeenLastCalledWith({ from: 1, to: 1, rows: [0, 1] });
    stop();
  });

  it('the unit of a template row survives the compact form', () => {
    const back = expandCompactSlice(compactSlice(slice([column(1, 'QTY')], [row('a', { QTY: '1' }, 4), row('b', { QTY: '2' })])));

    expect(back.rows.map((item) => (item as { unitId?: number | null }).unitId ?? null)).toEqual([4, null]);
  });
});
