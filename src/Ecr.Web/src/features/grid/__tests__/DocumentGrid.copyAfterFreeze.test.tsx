import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { DocumentGrid } from '../DocumentGrid';
import { resetPending } from '../pendingStore';
import { selectedRange } from '../selectionStore';

/**
 * fx-copy-after-freeze (tester, stand, 25.12): a cell is chosen, the frozen columns are changed in «View», the menu is closed, Ctrl+C.
 * The whole table went to the clipboard: the chosen cell was dropped because the person was in the menu.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => (
    <div data-testid="grid">
      <button
        type="button"
        onClick={(event) => {
          const at = { x: 1, y: 1 };
          event.currentTarget.dispatchEvent(new CustomEvent('focuscell', {
            bubbles: true, composed: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: at, end: at, range: { x: 1, y: 1, x1: 1, y1: 1 } },
          }));
        }}
      >
        second cell of the second row
      </button>
    </div>
  ),
}));

const column = (code: string, ordinal: number): ColumnDto => ({
  code, dataType: 'Decimal', defaultValue: null, displayFormat: null, header: code, id: ordinal + 1, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal, unitId: null, unitSymbol: null,
}) as ColumnDto;
const sliceOf = (labels: boolean): TableSliceDto => ({
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 4, columns: ['C1', 'C2', 'C3'].map(column),
  rows: ['r1', 'r2'].map((rowKey, ordinal) => ({
    cells: { C1: ordinal * 10 + 1, C2: ordinal * 10 + 2, C3: ordinal * 10 + 3 },
    isOrphaned: false, label: labels ? `Row ${rowKey}` : null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1',
  })),
}) as unknown as TableSliceDto;

let slice = sliceOf(false);
beforeEach(() => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) =>
    new Response(JSON.stringify(url.includes('/me/preferences') ? [] : slice), { status: 200, headers: { 'Content-Type': 'application/json' } })));
});
afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  localStorage.clear();
});

function show(tableDefId: number): void {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={12} tableInstanceId={4} tableDefId={tableDefId} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const view = (): HTMLElement => document.querySelector<HTMLElement>('[data-grid-view-menu]') as HTMLElement;

/** «View», «Freeze columns», the menu closed by the same button: the focus stays on it, outside the table. */
async function freeze(choice: string): Promise<void> {
  view().focus();
  fireEvent.click(view());
  const select = await waitFor(() => {
    const found = document.querySelector<HTMLSelectElement>('[data-frozen-columns] select');
    expect(found).not.toBeNull();

    return found as HTMLSelectElement;
  });
  select.focus();
  fireEvent.change(select, { target: { value: choice } });
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)));
  view().focus();
  fireEvent.click(view());
}

function copy(): ReturnType<typeof vi.fn> {
  const setData = vi.fn();
  fireEvent.copy(view(), { clipboardData: { setData } });

  return setData;
}

// The column of the labels takes the first place of the grid: the second cell of the grid is then the first column of data.
it.each([
  ['a table without row labels', 1, false, '12\n'],
  ['a table with row labels', 2, true, '11\n'],
])('frozen columns changed in «View»: the chosen cell stays chosen and Ctrl+C gives it (%s)', async (_name, tableDefId, labels, cell) => {
  slice = sliceOf(labels);
  show(tableDefId);
  fireEvent.click(await screen.findByText('second cell of the second row'));

  await freeze('2');

  expect(selectedRange(4, 202609)).toEqual({ fromRow: 1, toRow: 1, fromColumn: 1, toColumn: 1 });
  expect(copy()).toHaveBeenCalledWith('text/plain', cell);
});

it('nothing chosen: Ctrl+C gives nothing, not the whole table', async () => {
  slice = sliceOf(false);
  show(1);
  await screen.findByText('second cell of the second row');

  await freeze('2');

  expect(copy()).not.toHaveBeenCalled();
});
