import { createElement, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { completeCellNavigation, currentCellNavigation, requestCellNavigation, useCellNavigation } from '../cellNavigation';
import { DocumentGrid } from '../DocumentGrid';

/**
 * integ-table-filter-sort (review of #1416, item 2): navigating to a row that the active table filter hides used to do
 * nothing. Now the grid says the row is hidden by the filter and offers "clear filter": it removes the filters (the sort
 * stays) and then goes to the row.
 */
const revo = { scrollToCoordinate: vi.fn(() => Promise.resolve()), setCellsFocus: vi.fn(() => Promise.resolve()) };

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { source?: readonly { __rowKey?: string }[] }) =>
    createElement('revo-grid', {
      'data-testid': 'revogrid-stub',
      'data-order': (props.source ?? []).map((row) => row.__rowKey).join(','),
      ref: (node: HTMLElement | null) => {
        if (node !== null) Object.assign(node, revo);
      },
    }),
}));

const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202610, tableInstanceId: 1, formulaOverride: null,
  columns: [{
    code: 'A', dataType: 'Decimal', defaultValue: null, displayFormat: null, header: 'H-A', id: 1, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, scale: 0, unitId: null, unitSymbol: null,
  }],
  rows: [['r1', '5'], ['r2', '1'], ['r3', '9']].map(([rowKey, a], ordinal) => ({
    cells: { A: a }, isOrphaned: false, label: null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1',
  })),
} as unknown as TableSliceDto;

/** As `SheetTables`: the grid reads the request from the store, so it is `null` once the grid completes it. */
function Host(): JSX.Element {
  const navigateTo = useCellNavigation();

  return (
    <DocumentGrid
      documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202610}
      readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} navigateTo={navigateTo}
    />
  );
}

function show(): void {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } })));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Host />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function navigate(rowKey: string): void {
  requestCellNavigation({ tableDefId: 77, rowKey, columnCode: 'A' });
}

const order = (): string => screen.getByTestId('revogrid-stub').getAttribute('data-order') ?? '';

beforeEach(() => {
  revo.scrollToCoordinate.mockClear();
  revo.setCellsFocus.mockClear();
  // Filter A >= 3 hides r2; sort A descending stays after "clear filter".
  window.sessionStorage.setItem('ecr.tq.77', JSON.stringify({ filters: [{ col: 'A', op: 'ge', v: '3' }], sort: [{ col: 'A', dir: 'desc' }] }));
});

afterEach(() => {
  const pending = currentCellNavigation();
  if (pending !== null) completeCellNavigation(pending.seq);
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  window.sessionStorage.clear();
  window.history.replaceState(null, '', '/');
});

describe('DocumentGrid · navigation to a row hidden by the table filter', () => {
  it('says the row is hidden; "clear filter" removes the filters and goes to the row', async () => {
    navigate('r2');
    show();
    await waitFor(() => expect(order()).toBe('r3,r1'));

    const notice = await screen.findByTestId('tq-hidden-row');
    expect(notice.textContent).toContain('grid.query.hiddenRow');
    expect(revo.setCellsFocus).not.toHaveBeenCalled();
    await waitFor(() => expect(currentCellNavigation()).toBeNull());

    fireEvent.click(screen.getByRole('button', { name: /grid\.query\.showHidden/ }));

    // Filters gone, sort kept: r3 (9), r1 (5), r2 (1) — r2 is the third row.
    await waitFor(() => expect(order()).toBe('r3,r1,r2'));
    await waitFor(() => expect(revo.setCellsFocus).toHaveBeenCalledWith({ x: 0, y: 2 }, { x: 0, y: 2 }));
    expect(screen.queryByTestId('tq-hidden-row')).toBeNull();
    expect(JSON.parse(window.sessionStorage.getItem('ecr.tq.77') ?? '{}')).toEqual({ filters: [], sort: [{ col: 'A', dir: 'desc' }] });
  });

  it('a row that is not in the table at all shows no filter message', async () => {
    navigate('deleted');
    show();
    await waitFor(() => expect(order()).toBe('r3,r1'));
    await waitFor(() => expect(currentCellNavigation()).toBeNull());
    expect(screen.queryByTestId('tq-hidden-row')).toBeNull();
  });

  it('a visible row is reached without the message', async () => {
    navigate('r1');
    show();
    await waitFor(() => expect(revo.setCellsFocus).toHaveBeenCalledWith({ x: 0, y: 1 }, { x: 0, y: 1 }));
    expect(screen.queryByTestId('tq-hidden-row')).toBeNull();
  });
});
