import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { resetFocus } from '../focusStore';
import { NoLocalFlags } from '../cellState';
import { DocumentGrid, gridColumns } from '../DocumentGrid';
import { columnTotals, totalsRow, TotalsRowKey, type ColumnTotal } from '../gridTotals';
import { selectionStats, wholeColumnStats } from '../selectionStats';
import { SelectionSums, ShownSum } from '../statusSums';

/**
 * F193: the template can switch off the total under a column. The place under it is empty and says why; a selection still has its sum,
 * because the person asked for it. A column without the field (an older answer) shows its total as before.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { pinnedBottomSource?: unknown[] }) => (
    <div data-testid="revogrid-stub" data-pinned-bottom={JSON.stringify(props.pinnedBottomSource ?? null)} />
  ),
}));

type Column = ColumnDto & { readonly showTotal?: boolean };

function column(id: number, code: string, showTotal?: boolean, dataType: ColumnDto['dataType'] = 'Decimal'): Column {
  return {
    id,
    code,
    header: code,
    dataType,
    ordinal: id,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: 't',
    ...(showTotal === undefined ? {} : { showTotal }),
  };
}

const row = (rowKey: string, cells: Record<string, unknown>): RowDto =>
  ({ rowKey, ordinal: 1, rowKind: 'Item', label: rowKey, rowVersion: 'v1', isOrphaned: false, cells }) as RowDto;

function slice(columns: readonly Column[]): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [...columns],
    rows: [row('r1', { MASS: '10', DENS: '0.8' }), row('r2', { MASS: '2.5', DENS: '0.7' })],
  } as TableSliceDto;
}

const mixed = (): TableSliceDto => slice([column(1, 'MASS'), column(2, 'DENS', false)]);

function show(answer: TableSliceDto): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify(answer), { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const pinned = (): Record<string, unknown>[] =>
  JSON.parse(screen.getByTestId('revogrid-stub').dataset['pinnedBottom'] ?? 'null') as Record<string, unknown>[];

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetFocus();
  vi.unstubAllGlobals();
});

describe('F193: the total of a column is switched off in the template', () => {
  it('the page does not add up the column, and leaves the others alone', () => {
    const totals = columnTotals(mixed());

    expect(totals.has('DENS')).toBe(false);
    expect(totals.get('MASS')).toEqual({ sum: '12.5', count: 2 });
  });

  it('an answer without the field, and one that says «shown», have every total', () => {
    for (const shown of [undefined, true]) {
      expect(columnTotals(slice([column(1, 'MASS', shown), column(2, 'DENS', shown)])).get('DENS')).toEqual({ sum: '1.5', count: 2 });
    }
  });

  it('a long or filtered table: a sum that came from the server is not drawn either', () => {
    const server = new Map<string, ColumnTotal>([
      ['MASS', { sum: '1000', count: 900 }],
      ['DENS', { sum: '700', count: 900 }],
    ]);

    const model = totalsRow(mixed(), server, 'Total', null);

    expect(model['MASS']).toBe('1000');
    expect(model['DENS']).toBe('');
  });

  it('the grid gets the row «Total» with an empty place under the column', async () => {
    show(mixed());
    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinned()).toHaveLength(1));

    expect(pinned()[0]?.['MASS']).toBe('12.5');
    expect(pinned()[0]?.['DENS']).toBe('');
  });

  it('switched off for every column: there is no row «Total»', async () => {
    show(slice([column(1, 'MASS', false), column(2, 'DENS', false)]));
    await screen.findByTestId('revogrid-stub');

    // The other tests see the row in a fraction of this time.
    await expect(waitFor(() => expect(pinned()).toHaveLength(1), { timeout: 2000 })).rejects.toThrow();
    expect(pinned()).toEqual([]);
  });

  it('the empty place says why, even when the server gave a sum', () => {
    const server = new Map<string, ColumnTotal>([['DENS', { sum: '700', count: 900 }]]);
    const columns = gridColumns(mixed(), false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map() }, new Map(), new Map(), server);
    const properties = columns.find((item) => item.prop === 'DENS')?.cellProperties as unknown as (at: { model: unknown }) => { title?: string };

    const title = properties({ model: { __rowKey: TotalsRowKey } }).title ?? '';

    expect(title).toContain('grid.totalSwitchedOff');
    expect(title).not.toContain('grid.totalsCellHint');
  });

  it('a filter by the column gives no «Σ» line under the table', () => {
    const view = mixed();
    const query = { filters: [{ col: 'DENS' }], sort: [] } as unknown as Parameters<typeof ShownSum>[0]['query'];
    const result = { matched: 2, total: 2 } as unknown as Parameters<typeof ShownSum>[0]['result'];
    render(
      <MantineProvider>
        <ShownSum view={view} query={query} result={result} totals={null} overlay={{}} unitName={String} />
      </MantineProvider>,
    );

    expect(screen.queryByTestId('grid-status-shown-sum')).toBeNull();
  });

  it('selected cells still have a sum, in a short and in a long table', () => {
    const view = mixed();
    const input = {
      slice: view,
      columns: [{ prop: 'MASS' }, { prop: 'DENS' }],
      rows: view.rows.map((item) => ({ __rowKey: item.rowKey, ...item.cells })),
      range: { fromColumn: 1, toColumn: 1, fromRow: 0, toRow: 1 } as NonNullable<Parameters<typeof selectionStats>[0]['range']>,
    };

    expect(selectionStats(input)?.sum).toBe('1.5');
    expect(wholeColumnStats(input, new Map([['DENS', { sum: '700', count: 900 }]]))?.sum).toBe('700');
  });

  it('a long table with all its rows loaded: the whole column selected still has a sum', () => {
    const view = mixed();
    const source = {
      slice: view,
      columns: [{ prop: 'MASS' }, { prop: 'DENS' }],
      rows: view.rows.map((item) => ({ __rowKey: item.rowKey, ...item.cells })),
      range: { fromColumn: 1, toColumn: 1, fromRow: 0, toRow: 1 } as NonNullable<Parameters<typeof selectionStats>[0]['range']>,
    };
    render(
      <MantineProvider>
        <SelectionSums unitName={String} source={source} totals={columnTotals(view)} totalsNote={null}>
          nothing
        </SelectionSums>
      </MantineProvider>,
    );

    expect(screen.getByTestId('grid-status-sum').textContent).toMatch(/1.5/);
  });
});
