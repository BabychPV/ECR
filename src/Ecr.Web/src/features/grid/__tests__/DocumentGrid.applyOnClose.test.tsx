import { createElement } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * T4-03 (P2): a value typed in the editor silently vanished on a click on
 * another cell/button (Enter/Tab committed). RevoGrid commits an editor close
 * by click only with `applyOnClose`; Esc cancels in that case
 * (`cancelChanges`) - confirmed by a live run in Chromium: with the flag a
 * click into a cell/outside the grid gives `afteredit`, Esc does not, Tab/Enter unchanged.
 *
 * ⚠ The editor behavior itself is the library's and is not mounted in jsdom; what is proven here
 * is that the grid enables the flag (the "remove applyOnClose" mutation goes red).
 */
let lastProps: Record<string, unknown> = {};

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: Record<string, unknown>) => {
    lastProps = props;

    return createElement('revo-grid', { 'data-testid': 'revogrid-stub' });
  },
}));

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: 'Decimal',
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    scale: 2,
    unitId: null,
    unitSymbol: null,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1', 0)],
    rows: [
      { cells: { C1: '1' }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowVersion: 'v1', rowKind: 'Item' },
    ],
  };
}

beforeEach(() => {
  lastProps = {};
  vi.stubGlobal(
    'fetch',
    vi.fn(() =>
      Promise.resolve(
        new Response(JSON.stringify(sliceFixture()), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    ),
  );
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe('закриття редактора кліком фіксує значення (T4-03)', () => {
  it('сітка вмикає applyOnClose', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <DocumentGrid
            documentId={1}
            tableInstanceId={1}
            tableDefId={9}
            periodKey={202609}
            readOnly={false}
            allowsDynamicRows={false}
            maxDynamicRows={null}
            navigateTo={null}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await waitFor(() => expect(lastProps['source']).toBeDefined());

    expect(lastProps['applyOnClose']).toBe(true);
  });
});
