import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { showWarning } from '@/shared/ui/notify';
import { cancelAutosave } from '../autosave';
import { DocumentGrid } from '../DocumentGrid';
import { pendingSlice, resetPending } from '../pendingStore';

// The network of the parts loaded apart from the grid; `reset` - a page where none is loaded yet.
const network = vi.hoisted(() => ({ load: (): Promise<void> => Promise.resolve(), reset: [] as (() => void)[] }));
vi.mock('@/features/grid/lazyPiece', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/grid/lazyPiece')>();
  return {
    lazyPiece: <T,>(load: () => Promise<T>, failedKey: string) => {
      const make = () => original.lazyPiece(() => network.load().then(load), failedKey);
      let piece = make();
      network.reset.push(() => { piece = make(); });
      return { preload: () => piece.preload(), now: () => piece.now(), get: () => piece.get() };
    },
  };
});
const offline = (): Promise<void> => Promise.reject(new TypeError('Failed to fetch dynamically imported module'));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<object>()), showWarning: vi.fn() }));
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => (
    <div data-testid="revogrid-stub">
      {[0, 1].map((y) => (
        <button
          key={y}
          type="button"
          onClick={(event) => {
            const at = { x: 0, y };
            event.currentTarget.dispatchEvent(new CustomEvent('focuscell', {
              bubbles: true, composed: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: at, end: at, range: { x: 0, y, x1: 0, y1: y } },
            }));
          }}
        >
          {`row ${String(y + 1)}`}
        </button>
      ))}
    </div>
  ),
}));

const column = {
  code: 'C1', dataType: 'Int', defaultValue: null, displayFormat: null, header: 'C1', id: 1, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 0, unitId: null, unitSymbol: null,
} as ColumnDto;
const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 4, columns: [column],
  rows: ['r1', 'r2'].map((rowKey, ordinal) => ({ cells: { C1: 1 }, isOrphaned: false, label: null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1' })),
} as unknown as TableSliceDto;

beforeEach(() => {
  for (const reset of network.reset) reset();
  vi.mocked(showWarning).mockClear();
  // A save on its way: these tests look at what the paste put into the store, before the server has it.
  vi.stubGlobal('fetch', vi.fn(async (_url: string, init?: RequestInit) => init?.method === 'PATCH' ? new Promise<Response>(() => undefined) : new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } })));
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

async function open(): Promise<() => void> {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={12} tableInstanceId={4} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  const stub = await screen.findByTestId('revogrid-stub');
  return () => void fireEvent.paste(stub, { clipboardData: { getData: () => '7' } });
}
const written = (): string[] => [...pendingSlice(4, 202609).values()].map((edit) => `${edit.rowKey}=${String(edit.value)}`);

it('the part for pasting was not loaded: it is said, nothing is written; pasting again loads it anew and works', async () => {
  const load = vi.fn(offline);
  network.load = load;
  const paste = await open();

  paste();
  await waitFor(() => expect(showWarning).toHaveBeenCalledExactlyOnceWith(expect.stringContaining('grid.pasteNotLoaded')));
  expect(written()).toEqual([]);

  load.mockClear();
  load.mockImplementation(() => Promise.resolve());
  paste();
  await waitFor(() => expect(written()).toEqual(['r1=7']));
  expect(load).toHaveBeenCalledTimes(1);
  expect(showWarning).toHaveBeenCalledTimes(1);

  // Loaded now: the next paste is written in its own event, without waiting.
  fireEvent.click(screen.getByText('row 2'));
  paste();
  expect(written()).toEqual(['r1=7', 'r2=7']);
  expect(load).toHaveBeenCalledTimes(1);
});

it('a paste before the part is loaded goes to the cell chosen at the time of the paste, though the selection has moved', async () => {
  let arrive = (): void => undefined;
  const gate = new Promise<void>((resolve) => { arrive = resolve; });
  network.load = () => gate;
  const paste = await open();

  fireEvent.click(screen.getByText('row 1'));
  paste();
  fireEvent.click(screen.getByText('row 2'));
  expect(written()).toEqual([]);

  arrive();
  await waitFor(() => expect(written()).toEqual(['r1=7']));
  expect(showWarning).not.toHaveBeenCalled();
});
