import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * fx-table-filter-row-hatch: while a filter is active, a row edited so it no longer matches STAYS visible (until the
 * filter is re-applied) and carries a row-level mark — a side marker on the row's first cell plus aria text.
 *
 * AC-1: the mark and the aria text (`aria-describedby` → "no longer matches the filter").
 * AC-U: every column data type, with and without row labels (the first column is the label or the first data column).
 * AC-P: no request for the mark; models of unrelated rows keep their identity, and their cells carry no mark.
 * AC-D: the cached slice (values, order, ordinals, keys) and the shown row order are unchanged; Refresh re-applies.
 */

type Props = { class?: string | Record<string, boolean>; 'aria-describedby'?: string; 'data-row-stale'?: string };
type Col = { prop?: string; cellProperties?: (p: { model: Record<string, unknown>; prop?: string | undefined }) => Props | undefined };
type Source = readonly Record<string, unknown>[];
let last: { source?: Source; columns?: Col[] } = {};

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { source?: Source; columns?: Col[]; onAfteredit?: (event: { detail: unknown }) => void }) => {
    last = props;
    return (
      <div data-testid="revogrid-stub" data-order={(props.source ?? []).map((row) => String(row['__rowKey'])).join(',')}>
        <button type="button" onClick={() => props.onAfteredit?.({ detail: { prop: 'X', model: { __rowKey: 'r2' }, val: '' } })}>
          clear-r2
        </button>
      </div>
    );
  },
}));

const Values: Record<string, string> = {
  String: 'text', Int: '5', Decimal: '5.5', Bool: 'true', Date: '2026-01-15', Lookup: '3', Formula: '7', Unit: '2', Calculated: '8',
};
const DataTypes = Object.keys(Values);

function column(code: string, dataType: string, id: number): ColumnDto {
  return {
    code, dataType, defaultValue: null, displayFormat: null, header: `H-${code}`, id, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: dataType === 'Lookup' ? 9 : null, ordinal: id, unitId: null, unitSymbol: null,
  } as ColumnDto;
}

function fixture(dataType: string, labelled: boolean, rowKind: string): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: {}, periodKey: 202610, tableInstanceId: 1, formulaOverride: null,
    columns: [column('X', dataType, 1), column('N', 'String', 2)],
    rows: ['r1', 'r2', 'r3', 'r4'].map((rowKey, ordinal) => ({
      cells: { X: rowKey === 'r4' ? null : Values[dataType], N: `n-${rowKey}` },
      isOrphaned: false, label: labelled ? `Label ${rowKey}` : null, ordinal, rowKey, rowKind, rowVersion: 'v1',
    })),
  } as unknown as TableSliceDto;
}

const fetchMock = vi.fn();
let client: QueryClient;

function show(slice: TableSliceDto): void {
  fetchMock.mockImplementation(async (url: string) =>
    new Response(JSON.stringify(String(url).includes('/compact') || String(url).includes('/tables/') ? slice : []), {
      status: 200, headers: { 'Content-Type': 'application/json' },
    }));
  vi.stubGlobal('fetch', fetchMock);
  // Filter: X is not empty → r1, r2, r3 (r4 is empty).
  // Filters live in the tab session, never in the link (review #1416).
  window.sessionStorage.setItem('ecr.tq.77', JSON.stringify({ filters: [{ col: 'X', op: 'notEmpty' }], sort: [] }));
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202610} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const order = (): string => screen.getByTestId('revogrid-stub').getAttribute('data-order') ?? '';
const classOf = (props: Props | undefined): string =>
  typeof props?.class === 'string' ? props.class : Object.entries(props?.class ?? {}).filter(([, on]) => on).map(([name]) => name).join(' ');
const firstCell = (rowKey: string): Props | undefined => {
  const first = last.columns?.[0];
  return first?.cellProperties?.({ model: { __rowKey: rowKey }, prop: first.prop });
};

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  fetchMock.mockReset();
  window.sessionStorage.clear();
  window.history.replaceState(null, '', '/');
});

const Cases = DataTypes.flatMap((dataType) => [
  { dataType, labelled: true, rowKind: 'Item' },
  { dataType, labelled: false, rowKind: 'Dynamic' },
]);

describe('table filter: an edited row that no longer matches stays, with a row mark', () => {
  it.each(Cases)('$dataType, labels: $labelled, rows: $rowKind', async ({ dataType, labelled, rowKind }) => {
    const slice = fixture(dataType, labelled, rowKind);
    show(slice);
    await waitFor(() => expect(order()).toBe('r1,r2,r3'));
    await waitFor(() => expect(document.querySelector('[data-table-query-bar]')).not.toBeNull());
    const before = last.source!;
    const requests = fetchMock.mock.calls.length;
    for (const key of ['r1', 'r2', 'r3']) expect(classOf(firstCell(key))).not.toContain('ecr-row-stale');

    // A person edits an input cell; a computed cell (Formula/Calculated) changes by recalculation (a new slice from the server).
    // ✎ Paging: the rows lie in the table's page entry (one page here).
    const sliceQuery = client.getQueryCache().getAll().find((q) => q.queryKey[0] === 'table-slice' && q.queryKey[3] === 'page')!;
    const page = sliceQuery.state.data as { slice: TableSliceDto };
    const computed = dataType === 'Formula' || dataType === 'Calculated';
    const stored = computed
      ? { ...slice, rows: slice.rows.map((row) => (row.rowKey === 'r2' ? { ...row, cells: { ...row.cells, X: null } } : row)) }
      : slice;
    if (computed) act(() => client.setQueryData(sliceQuery.queryKey, { ...page, slice: stored }));
    else fireEvent.click(screen.getByRole('button', { name: 'clear-r2' }));
    await waitFor(() => expect(document.querySelector('[data-tq-stale]')).not.toBeNull());

    // AC-D: the row stays where it was; the stored slice holds only what the server holds (the edit is pending, not stored).
    expect(order()).toBe('r1,r2,r3');
    const cached = (sliceQuery.state.data as { slice: TableSliceDto }).slice;
    expect(cached.rows.map((row) => [row.rowKey, row.ordinal, row.cells['X']])).toEqual(stored.rows.map((row) => [row.rowKey, row.ordinal, row.cells['X']]));

    // AC-1: a side mark on the row's first cell, and aria text that says why.
    const marked = firstCell('r2');
    expect(classOf(marked)).toContain('ecr-row-stale');
    const describedBy = marked?.['aria-describedby'];
    expect(describedBy).toBeTruthy();
    expect(document.getElementById(describedBy!)?.textContent).toContain('grid.query.rowStale');

    // AC-P: unrelated rows — no mark, same model objects; no extra requests.
    for (const key of ['r1', 'r3']) {
      expect(classOf(firstCell(key))).not.toContain('ecr-row-stale');
      // (A recalculated slice from the server rebuilds the models by itself — PSS-18 caches by row object — so the
      // identity is asserted for the edit path, where only the mark could add work.)
      if (!computed) expect(last.source!.find((row) => row['__rowKey'] === key)).toBe(before.find((row) => row['__rowKey'] === key));
    }
    expect(fetchMock.mock.calls.slice(requests).filter(([, init]) => (init as RequestInit | undefined)?.method !== 'PATCH')).toEqual([]);

    // Refresh re-applies the filter: the row leaves, the mark goes.
    await act(async () => {
      fireEvent.click(document.querySelector('[data-tq-refresh]') as HTMLElement);
    });
    await waitFor(() => expect(order()).toBe('r1,r3'));
    expect(classOf(firstCell('r1'))).not.toContain('ecr-row-stale');
  });
});
