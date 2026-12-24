import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { frozenColumnsKey } from '@/features/preferences/frozenColumnsSync';
import { cancelAutosave } from '../autosave';
import { DocumentGrid } from '../DocumentGrid';
import { pendingSlice, resetPending } from '../pendingStore';
import { selectedRange } from '../selectionStore';

/**
 * A person clicks a cell while the table is still settling, then pastes: what arrives late (here the person's own choice of frozen columns, read
 * from the server) builds the grid anew. The paste belongs to the clicked cell all the same.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => (
    <div data-testid="grid">
      <button
        type="button"
        onClick={(event) => {
          const at = { x: 2, y: 1 };
          event.currentTarget.dispatchEvent(new CustomEvent('focuscell', {
            bubbles: true, composed: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: at, end: at, range: { x: 2, y: 1, x1: 2, y1: 1 } },
          }));
        }}
      >
        row 2, C3
      </button>
      <button
        type="button"
        onClick={(event) => {
          const at = { x: 2, y: 0 };
          event.currentTarget.dispatchEvent(new CustomEvent('focuscell', {
            bubbles: true, composed: true, detail: { rowType: 'rowPinEnd', colType: 'rgCol', focus: at, end: at, range: { x: 2, y: 0, x1: 2, y1: 0 } },
          }));
        }}
      >
        the total, C3
      </button>
    </div>
  ),
}));

const column = (code: string, ordinal: number): ColumnDto => ({
  code, dataType: 'Decimal', defaultValue: null, displayFormat: null, header: code, id: ordinal + 1, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal, unitId: null, unitSymbol: null,
}) as ColumnDto;
const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 4, columns: ['C1', 'C2', 'C3'].map(column),
  rows: ['r1', 'r2'].map((rowKey, ordinal) => ({ cells: { C1: 1, C2: 1, C3: 1 }, isOrphaned: false, label: null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1' })),
} as unknown as TableSliceDto;

let preferencesCome = (): void => undefined;
beforeEach(() => {
  const gate = new Promise<void>((resolve) => { preferencesCome = resolve; });
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const preferences = url.includes('/me/preferences');
    if (preferences) await gate;
    return new Response(JSON.stringify(preferences ? [{ key: frozenColumnsKey(1), value: 1 }] : slice), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
});
afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  localStorage.clear();
});

it('a cell, then the total row was chosen when they come: the cursor is back on the cell, and a paste goes there', async () => {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={12} tableInstanceId={4} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  fireEvent.click(await screen.findByText('row 2, C3'));
  fireEvent.click(screen.getByText('the total, C3'));
  await act(async () => {
    preferencesCome();
    await new Promise((resolve) => setTimeout(resolve, 50));
  });

  fireEvent.paste(screen.getByTestId('grid'), { clipboardData: { getData: () => '7' } });

  await waitFor(() => expect(written()).toEqual(['r2.C3=7']));
});

it('the person is elsewhere when they come: nothing stays chosen that the table does not show', async () => {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <button type="button">elsewhere</button>
        <DocumentGrid documentId={12} tableInstanceId={4} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  fireEvent.click(await screen.findByText('row 2, C3'));
  expect(selectedRange(4, 202609)).not.toBeNull();
  screen.getByText('elsewhere').focus();
  await act(async () => {
    preferencesCome();
    await new Promise((resolve) => setTimeout(resolve, 50));
  });

  expect(selectedRange(4, 202609)).toBeNull();
});

const written = (): string[] => [...pendingSlice(4, 202609).values()].map((edit) => `${edit.rowKey}.${edit.columnCode}=${String(edit.value)}`);

it.each([
  ['the focus is in the grid', (): Element => screen.getByTestId('grid')],
  ['the focus fell to the page', (): Element => document.body],
])('the frozen columns of the person come after the click: the paste goes into the clicked cell (%s)', async (_name, target) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={12} tableInstanceId={4} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  fireEvent.click(await screen.findByText('row 2, C3'));
  await act(async () => {
    preferencesCome();
    await new Promise((resolve) => setTimeout(resolve, 50));
  });

  fireEvent.paste(target(), { clipboardData: { getData: () => '7' } });

  await waitFor(() => expect(written()).toEqual(['r2.C3=7']));
});
